using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Traffic.Core.Messaging;
using Traffic.Database.Migrations;

namespace Traffic.Analytics.Engine.Tests.Fixtures;

public class EngineCollectionFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("TrafficDb")
        .WithUsername("admin")
        .WithPassword("password")
        .Build();

    private readonly IContainer _rabbit = new ContainerBuilder()
        .WithImage("rabbitmq:3-management")
        .WithPortBinding(5672, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer()
            .UntilPortIsAvailable(5672, w => w.WithTimeout(TimeSpan.FromSeconds(30))))
        .Build();

    private readonly IContainer _wiremock = new ContainerBuilder()
        .WithImage("wiremock/wiremock:3.13.2")
        .WithPortBinding(8080, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer()
            .UntilHttpRequestIsSucceeded(
                r => r.ForPath("/__admin/health").ForPort(8080),
                w => w.WithTimeout(TimeSpan.FromSeconds(30))))
        .Build();

    private bool _migrated;
    private readonly HttpClient _httpClient = new();

    public string PostgresConnectionString => _postgres.GetConnectionString();
    public int RmqPort => _rabbit.GetMappedPublicPort(5672);
    public int WiremockPort => _wiremock.GetMappedPublicPort(8080);
    public string WiremockUrl => $"http://localhost:{WiremockPort}";

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbit.StartAsync(), _wiremock.StartAsync());
        RunMigrationsOnce();
    }

    public async Task DisposeAsync()
    {
        _httpClient.Dispose();
        await Task.WhenAll(_wiremock.DisposeAsync().AsTask(), _rabbit.DisposeAsync().AsTask(), _postgres.DisposeAsync().AsTask());
    }

    private void RunMigrationsOnce()
    {
        if (!_migrated)
        {
            DbUpRunner.Run(PostgresConnectionString);
            _migrated = true;
        }
    }

    public async Task ResetRabbitMqAsync()
    {
        var factory = new ConnectionFactory { HostName = "localhost", Port = RmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();

        try { await channel.QueueDeleteAsync(Topology.MainQueue); } catch { }
        try { await channel.QueueDeleteAsync(Topology.RetryQueue); } catch { }
        try { await channel.QueueDeleteAsync(Topology.DlxQueue); } catch { }
        try { await channel.ExchangeDeleteAsync(Topology.MainExchange); } catch { }
        try { await channel.ExchangeDeleteAsync(Topology.RetryExchange); } catch { }
        try { await channel.ExchangeDeleteAsync(Topology.DlxExchange); } catch { }
    }

    public async Task ResetPostgresAsync()
    {
        await using var conn = new NpgsqlConnection(PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "TRUNCATE TABLE vehicledetections, processed_events, poisoned_detections, outbox_messages RESTART IDENTITY CASCADE";
        try { await cmd.ExecuteNonQueryAsync(); } catch { }
    }

    public async Task SetWireMockStubAsync(int statusCode, bool? compatible = null)
    {
        await _httpClient.DeleteAsync($"{WiremockUrl}/__admin/mappings");

        object mapping;
        if (statusCode == 200 && compatible.HasValue)
        {
            mapping = new
            {
                request = new
                {
                    method = "GET",
                    urlPattern = "/api/v1/schemas/.+/versions/.+/compatibility"
                },
                response = new
                {
                    status = 200,
                    jsonBody = new { name = "test-schema", version = 1, compatible = compatible.Value },
                    headers = new { ContentType = "application/json" }
                }
            };
        }
        else
        {
            mapping = new
            {
                request = new
                {
                    method = "GET",
                    urlPattern = "/api/v1/schemas/.+/versions/.+/compatibility"
                },
                response = new
                {
                    status = statusCode
                }
            };
        }

        var json = JsonSerializer.Serialize(mapping);
        var response = await _httpClient.PostAsync(
            $"{WiremockUrl}/__admin/mappings",
            new StringContent(json, Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
    }
}
