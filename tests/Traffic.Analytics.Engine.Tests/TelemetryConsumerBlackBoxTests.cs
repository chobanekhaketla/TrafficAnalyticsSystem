using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Traffic.Analytics.Engine.Configuration;
using Traffic.Analytics.Engine.Services;
using Traffic.Core.Clients;
using Traffic.Core.Messaging;
using Traffic.Core.Models;

namespace Traffic.Analytics.Engine.Tests;

public class TelemetryConsumerBlackBoxTests : IAsyncLifetime
{
    private PostgreSqlContainer _postgres = null!;
    private IContainer _rabbit = null!;
    private IContainer _wiremock = null!;
    private IHost _consumerHost = null!;

    private readonly HttpClient _httpClient = new();

    public async Task InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder()
            .WithImage("postgres:16-alpine")
            .WithDatabase("TrafficDb")
            .WithUsername("admin")
            .WithPassword("password")
            .Build();
        await _postgres.StartAsync();

        var schemaSql = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "../../../../../db/init/01-tables.sql"));
        await using var pgInit = new NpgsqlConnection(_postgres.GetConnectionString());
        await pgInit.OpenAsync();
        await using var pgCmd = pgInit.CreateCommand();
        pgCmd.CommandText = schemaSql;
        await pgCmd.ExecuteNonQueryAsync();

        _rabbit = new ContainerBuilder()
            .WithImage("rabbitmq:3-management")
            .WithPortBinding(5672, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilPortIsAvailable(5672, w => w.WithTimeout(TimeSpan.FromSeconds(30))))
            .Build();
        await _rabbit.StartAsync();

        _wiremock = new ContainerBuilder()
            .WithImage("wiremock/wiremock:3.13.2")
            .WithPortBinding(8080, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(
                    r => r.ForPath("/__admin/health").ForPort(8080),
                    w => w.WithTimeout(TimeSpan.FromSeconds(30))))
            .Build();
        await _wiremock.StartAsync();

        var wiremockPort = _wiremock.GetMappedPublicPort(8080);
        var wiremockUrl = $"http://localhost:{wiremockPort}";
        var rmqPort = _rabbit.GetMappedPublicPort(5672);

        _consumerHost = Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration((ctx, config) =>
            {
                config.Sources.Clear();
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:ConnectionString"] = _postgres.GetConnectionString(),
                    ["RabbitMQ:Host"] = "localhost",
                    ["SchemaRegistry:BaseUrl"] = wiremockUrl,
                    ["Retry:RetryDelayTtlMs"] = "2000",
                    ["AnalyticsEngine:HealthPort"] = "0",
                });
            })
            .ConfigureServices((ctx, services) =>
            {
                services.Configure<DatabaseOptions>(
                    ctx.Configuration.GetSection(DatabaseOptions.SectionName));
                services.Configure<RabbitMqOptions>(
                    ctx.Configuration.GetSection(RabbitMqOptions.SectionName));
                services.Configure<AnalyticsEngineOptions>(
                    ctx.Configuration.GetSection(AnalyticsEngineOptions.SectionName));
                services.Configure<RetryOptions>(
                    ctx.Configuration.GetSection(RetryOptions.SectionName));

                var connectionString = ctx.Configuration.GetValue<string>("Database:ConnectionString")!;
                var schemaUrl = ctx.Configuration.GetValue<string>("SchemaRegistry:BaseUrl")!;

                services.AddHttpClient<ISchemaRegistryClient, SchemaRegistryClient>(client =>
                {
                    client.BaseAddress = new Uri(schemaUrl);
                    client.Timeout = TimeSpan.FromSeconds(5);
                });

                services.AddSingleton(NpgsqlDataSource.Create(connectionString));
                services.AddSingleton<IConnectionFactory>(
                    new ConnectionFactory { HostName = "localhost", Port = rmqPort });
                services.AddHostedService<TelemetryConsumerService>();
            })
            .ConfigureLogging(logging => logging.ClearProviders())
            .Build();

        await _consumerHost.StartAsync();
        await Task.Delay(2000);
    }

    public async Task DisposeAsync()
    {
        if (_consumerHost != null)
        {
            await _consumerHost.StopAsync(TimeSpan.FromSeconds(5));
            _consumerHost.Dispose();
        }
        _httpClient.Dispose();
        if (_wiremock != null) await _wiremock.DisposeAsync();
        if (_rabbit != null) await _rabbit.DisposeAsync();
        if (_postgres != null) await _postgres.DisposeAsync();
    }

    private async Task SetWireMockStub(int statusCode, bool? compatible = null)
    {
        var wiremockUrl = $"http://localhost:{_wiremock.GetMappedPublicPort(8080)}";
        await _httpClient.DeleteAsync($"{wiremockUrl}/__admin/mappings");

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
            $"{wiremockUrl}/__admin/mappings",
            new StringContent(json, Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
    }

    private async Task<string> PublishTestMessageAsync()
    {
        var envelopeJson = CreateTestEnvelopeJson(out var eventId);
        var rmqPort = _rabbit.GetMappedPublicPort(5672);
        var factory = new ConnectionFactory { HostName = "localhost", Port = rmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();

        var body = Encoding.UTF8.GetBytes(envelopeJson);
        var props = new BasicProperties { Persistent = true };

        await channel.BasicPublishAsync(
            exchange: Topology.MainExchange,
            routingKey: Topology.MainRoutingKey,
            mandatory: false,
            basicProperties: props,
            body: body);

        return eventId;
    }

    private static string CreateTestEnvelopeJson(out string eventId)
    {
        eventId = Guid.NewGuid().ToString("N");
        var detection = new VehicleDetection
        {
            EventId = eventId,
            CameraId = "B5-CAM-01",
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            VehicleType = VehicleType.Car,
            Confidence = 0.95,
            TripwireId = "B5-Tripwire",
            BoundingBox = new BoundingBox { X = 10, Y = 20, Width = 100, Height = 200 }
        };
        var payload = detection.ToByteArray();

        var envelope = new
        {
            eventType = "VehicleDetected.v1",
            eventId,
            idempotencyKey = Guid.NewGuid().ToString("D"),
            producerId = "b5-test-producer",
            correlationId = Guid.NewGuid().ToString("D"),
            schemaVersion = 1,
            occurredAt = DateTime.UtcNow,
            payload = Convert.ToBase64String(payload),
            contentType = "application/x-protobuf"
        };
        return JsonSerializer.Serialize(envelope);
    }

    private async Task<bool> WaitForTableRowAsync(string sql, int timeoutMs = 30000)
    {
        await using var conn = new NpgsqlConnection(_postgres.GetConnectionString());
        await conn.OpenAsync();

        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            if (count > 0) return true;
            await Task.Delay(500);
        }
        return false;
    }

    [Fact]
    public async Task CompatibleSchema_StoresDetectionInDatabase()
    {
        await SetWireMockStub(200, compatible: true);
        var eventId = await PublishTestMessageAsync();

        var found = await WaitForTableRowAsync(
            $"SELECT COUNT(*) FROM vehicledetections WHERE eventid = '{eventId}'",
            timeoutMs: 15000);

        Assert.True(found, $"Expected row in VehicleDetections for EventId={eventId}");
    }

    [Fact]
    public async Task IncompatibleSchema_SendsToPoisonedDetections()
    {
        await SetWireMockStub(200, compatible: false);
        await PublishTestMessageAsync();

        var found = await WaitForTableRowAsync(
            "SELECT COUNT(*) FROM poisoned_detections",
            timeoutMs: 15000);

        Assert.True(found, "Expected row in poisoned_detections for incompatible message");
    }

    [Fact]
    public async Task UnreachableSchemaRegistry_ExhaustsRetries_SendsToPoisonedDetections()
    {
        await SetWireMockStub(503);
        await PublishTestMessageAsync();

        var found = await WaitForTableRowAsync(
            "SELECT COUNT(*) FROM poisoned_detections",
            timeoutMs: 90000);

        Assert.True(found, "Expected row in poisoned_detections after Unreachable retries exhausted");
    }
}
