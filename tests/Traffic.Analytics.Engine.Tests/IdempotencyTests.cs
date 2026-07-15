using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using Traffic.Analytics.Engine.Configuration;
using Traffic.Analytics.Engine.Services;
using Traffic.Analytics.Engine.Tests.Fixtures;
using Traffic.Core.Clients;
using Traffic.Core.Messaging;
using Traffic.Core.Models;

namespace Traffic.Analytics.Engine.Tests;

[Collection("EngineCollection")]
public class IdempotencyTests : IAsyncLifetime
{
    private readonly EngineCollectionFixture _fixture;
    private IHost _consumerHost = null!;

    public IdempotencyTests(EngineCollectionFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await _fixture.ResetRabbitMqAsync();
        await _fixture.ResetPostgresAsync();
        await _fixture.SetWireMockStubAsync(200, compatible: true);

        _consumerHost = Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration((ctx, config) =>
            {
                config.Sources.Clear();
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:ConnectionString"] = _fixture.PostgresConnectionString,
                    ["RabbitMQ:Host"] = "localhost",
                    ["SchemaRegistry:BaseUrl"] = _fixture.WiremockUrl,
                    ["Retry:RetryDelayTtlMs"] = "100",
                    ["AnalyticsEngine:HealthPort"] = "0",
                });
            })
            .ConfigureServices((ctx, services) =>
            {
                services.Configure<DatabaseOptions>(ctx.Configuration.GetSection(DatabaseOptions.SectionName));
                services.Configure<RabbitMqOptions>(ctx.Configuration.GetSection(RabbitMqOptions.SectionName));
                services.Configure<AnalyticsEngineOptions>(ctx.Configuration.GetSection(AnalyticsEngineOptions.SectionName));
                services.Configure<RetryOptions>(ctx.Configuration.GetSection(RetryOptions.SectionName));

                var connectionString = ctx.Configuration.GetValue<string>("Database:ConnectionString")!;
                var schemaUrl = ctx.Configuration.GetValue<string>("SchemaRegistry:BaseUrl")!;

                services.AddHttpClient<ISchemaRegistryClient, SchemaRegistryClient>(client =>
                {
                    client.BaseAddress = new Uri(schemaUrl);
                    client.Timeout = TimeSpan.FromSeconds(5);
                });

                services.AddSingleton(NpgsqlDataSource.Create(connectionString));
                services.AddSingleton<IConnectionFactory>(
                    new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort });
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
    }

    [Fact]
    public async Task SameIdempotencyKeyTwice_NoDuplicateVehicleDetection()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var idempotencyKey = Guid.NewGuid().ToString("D");
        var eventId = Guid.NewGuid().ToString("N");

        await PublishMessageAsync(eventId, idempotencyKey, suffix);

        var found = await WaitForTableRowAsync(
            $"SELECT COUNT(*) FROM vehicledetections WHERE eventid = '{eventId}'", timeoutMs: 15000);
        Assert.True(found, "Expected first delivery to create VehicleDetection row");

        await PublishMessageAsync(eventId, idempotencyKey, suffix);

        await Task.Delay(3000);

        var count = await GetRowCountAsync($"SELECT COUNT(*) FROM vehicledetections WHERE eventid = '{eventId}'");
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task OnConflictDoNothing_ProcessedEventsHasSingleRow()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var idempotencyKey = Guid.NewGuid().ToString("D");
        var eventId = Guid.NewGuid().ToString("N");

        await PublishMessageAsync(eventId, idempotencyKey, suffix);

        var found = await WaitForTableRowAsync(
            $"SELECT COUNT(*) FROM vehicledetections WHERE eventid = '{eventId}'", timeoutMs: 15000);
        Assert.True(found, "Expected first delivery to succeed");

        await PublishMessageAsync(eventId, idempotencyKey, suffix);

        await Task.Delay(3000);

        var processedCount = await GetRowCountAsync(
            $"SELECT COUNT(*) FROM processed_events WHERE idempotency_key = '{idempotencyKey}'");
        Assert.Equal(1, processedCount);
    }

    private async Task PublishMessageAsync(string eventId, string idempotencyKey, string suffix)
    {
        var detection = new VehicleDetection
        {
            EventId = eventId,
            CameraId = $"CAM-{suffix}",
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            VehicleType = VehicleType.Car,
            Confidence = 0.95,
            TripwireId = $"tw-{suffix}",
            BoundingBox = new BoundingBox { X = 10, Y = 20, Width = 100, Height = 200 }
        };
        var payload = detection.ToByteArray();
        var envelope = new
        {
            eventType = "VehicleDetected.v1",
            eventId,
            idempotencyKey,
            producerId = "idempotency-test",
            correlationId = Guid.NewGuid().ToString("D"),
            schemaVersion = 1,
            occurredAt = DateTime.UtcNow,
            payload = Convert.ToBase64String(payload),
            contentType = "application/x-protobuf"
        };
        var envelopeJson = JsonSerializer.Serialize(envelope);

        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        var body = Encoding.UTF8.GetBytes(envelopeJson);
        var props = new BasicProperties { Persistent = true };
        await channel.BasicPublishAsync(exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, mandatory: false, basicProperties: props, body: body);
    }

    private async Task<bool> WaitForTableRowAsync(string sql, int timeoutMs = 30000)
    {
        await using var conn = new NpgsqlConnection(_fixture.PostgresConnectionString);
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

    private async Task<int> GetRowCountAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_fixture.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }
}
