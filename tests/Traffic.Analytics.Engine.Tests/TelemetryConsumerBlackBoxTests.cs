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
public class TelemetryConsumerBlackBoxTests : IAsyncLifetime
{
    private readonly EngineCollectionFixture _fixture;
    private IHost _consumerHost = null!;

    public TelemetryConsumerBlackBoxTests(EngineCollectionFixture fixture)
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
                    ["Retry:RetryDelayTtlMs"] = "2000",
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

    private async Task<string> PublishTestMessageAsync()
    {
        var envelopeJson = CreateTestEnvelopeJson(out var eventId);
        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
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

    [Fact]
    public async Task CompatibleSchema_StoresDetectionInDatabase()
    {
        await _fixture.SetWireMockStubAsync(200, compatible: true);
        var eventId = await PublishTestMessageAsync();

        var found = await WaitForTableRowAsync(
            $"SELECT COUNT(*) FROM vehicledetections WHERE eventid = '{eventId}'",
            timeoutMs: 15000);

        Assert.True(found, $"Expected row in VehicleDetections for EventId={eventId}");
    }

    [Fact]
    public async Task CompatibleSchema_PersistsProducerId()
    {
        await _fixture.SetWireMockStubAsync(200, compatible: true);
        var eventId = await PublishTestMessageAsync();

        var found = await WaitForTableRowAsync(
            $"SELECT COUNT(*) FROM vehicledetections WHERE eventid = '{eventId}'",
            timeoutMs: 15000);
        Assert.True(found, $"Expected row in VehicleDetections for EventId={eventId}");

        await using var conn = new NpgsqlConnection(_fixture.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT producerid FROM vehicledetections WHERE eventid = '{eventId}'";
        var producerId = (string?)await cmd.ExecuteScalarAsync();

        Assert.Equal("b5-test-producer", producerId);
    }

    [Fact]
    public async Task IncompatibleSchema_SendsToPoisonedDetections()
    {
        await _fixture.SetWireMockStubAsync(200, compatible: false);
        await PublishTestMessageAsync();

        var found = await WaitForTableRowAsync(
            "SELECT COUNT(*) FROM poisoned_detections",
            timeoutMs: 15000);

        Assert.True(found, "Expected row in poisoned_detections for incompatible message");
    }

    [Fact]
    public async Task UnreachableSchemaRegistry_ExhaustsRetries_SendsToPoisonedDetections()
    {
        await _fixture.SetWireMockStubAsync(503);
        await PublishTestMessageAsync();

        var found = await WaitForTableRowAsync(
            "SELECT COUNT(*) FROM poisoned_detections",
            timeoutMs: 90000);

        Assert.True(found, "Expected row in poisoned_detections after Unreachable retries exhausted");
    }
}
