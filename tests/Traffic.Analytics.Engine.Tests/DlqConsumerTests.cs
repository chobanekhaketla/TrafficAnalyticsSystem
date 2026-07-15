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
public class DlqConsumerTests : IAsyncLifetime
{
    private readonly EngineCollectionFixture _fixture;
    private IHost _consumerHost = null!;

    public DlqConsumerTests(EngineCollectionFixture fixture)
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
    public async Task DlqConsumer_PicksUpMessageAndWritesToPoisonedDetections()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var rawPayload = CreateTestEnvelopeJson(suffix, out _, out _);
        await PublishToDlxQueueAsync(rawPayload);

        var found = await WaitForTableRowAsync($"SELECT COUNT(*) FROM poisoned_detections WHERE raw_payload = '{rawPayload.Replace("'", "''")}'", timeoutMs: 15000);
        Assert.True(found, "Expected row in poisoned_detections with matching raw_payload");
    }

    [Fact]
    public async Task MalformedPoisonMessage_DoesNotCrashConsumer()
    {
        await PublishToDlxQueueAsync("this is not valid json");

        var suffix = Guid.NewGuid().ToString("N");
        var validPayload = CreateTestEnvelopeJson(suffix, out _, out _);
        await PublishToDlxQueueAsync(validPayload);

        var found = await WaitForTableRowAsync($"SELECT COUNT(*) FROM poisoned_detections WHERE raw_payload = '{validPayload.Replace("'", "''")}'", timeoutMs: 15000);
        Assert.True(found, "Expected valid message after malformed one to still be processed");
    }

    [Fact]
    public async Task DlqConsumer_LogsExceptionMessageInPoisonedDetections()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var rawPayload = CreateTestEnvelopeJson(suffix, out _, out _);
        await PublishToDlxQueueAsync(rawPayload);

        var found = await WaitForTableRowAsync(
            $"SELECT COUNT(*) FROM poisoned_detections WHERE exception_message IS NOT NULL AND exception_message != ''", timeoutMs: 15000);
        Assert.True(found, "Expected exception_message to be populated in poisoned_detections");
    }

    private async Task<string> PublishToDlxQueueAsync(string payload)
    {
        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();

        await channel.ExchangeDeclareAsync(exchange: Topology.DlxExchange, type: ExchangeType.Direct, durable: true);
        await channel.QueueDeclareAsync(queue: Topology.DlxQueue, durable: true, exclusive: false, autoDelete: false);
        await channel.QueueBindAsync(queue: Topology.DlxQueue, exchange: Topology.DlxExchange, routingKey: Topology.DlxRoutingKey);

        var body = Encoding.UTF8.GetBytes(payload);
        var props = new BasicProperties { Persistent = true };
        await channel.BasicPublishAsync(exchange: Topology.DlxExchange, routingKey: Topology.DlxRoutingKey, mandatory: false, basicProperties: props, body: body);
        return payload;
    }

    private static string CreateTestEnvelopeJson(string suffix, out string eventId, out string idempotencyKey)
    {
        eventId = Guid.NewGuid().ToString("N");
        idempotencyKey = Guid.NewGuid().ToString("D");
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
            producerId = "dlq-test",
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
}
