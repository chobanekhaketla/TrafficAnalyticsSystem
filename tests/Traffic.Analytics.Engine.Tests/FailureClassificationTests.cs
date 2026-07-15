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
public class FailureClassificationTests : IAsyncLifetime
{
    private readonly EngineCollectionFixture _fixture;
    private IHost _consumerHost = null!;

    public FailureClassificationTests(EngineCollectionFixture fixture)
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
                    ["Retry:RetryDelayTtlMs"] = "5000",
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
    public async Task ProtobufParseFailure_GoesDirectlyToDeadLetterQueue()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var envelopeJson = CreateInvalidProtobufEnvelopeJson(suffix, out _);

        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        var body = Encoding.UTF8.GetBytes(envelopeJson);
        var props = new BasicProperties { Persistent = true };
        await channel.BasicPublishAsync(exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, mandatory: false, basicProperties: props, body: body);

        // A permanently malformed payload never succeeds on retry, so it should be
        // rejected straight to the DLQ instead of cycling through the retry queue.
        BasicGetResult? retryMsg = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && retryMsg == null)
        {
            await Task.Delay(200);
            retryMsg = await ConsumeSingleAsync(Topology.RetryQueue);
        }
        Assert.Null(retryMsg);

        var found = await WaitForTableRowAsync("SELECT COUNT(*) FROM poisoned_detections", timeoutMs: 15000);
        Assert.True(found, "Expected poisoned_detections row without any retry cycle");
    }

    [Fact]
    public async Task DomainValidationFailure_EmptyCameraId_GoesDirectlyToDeadLetterQueue()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var envelopeJson = CreateEmptyCameraIdEnvelopeJson(suffix, out _);

        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        var body = Encoding.UTF8.GetBytes(envelopeJson);
        var props = new BasicProperties { Persistent = true };
        await channel.BasicPublishAsync(exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, mandatory: false, basicProperties: props, body: body);

        BasicGetResult? retryMsg = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && retryMsg == null)
        {
            await Task.Delay(200);
            retryMsg = await ConsumeSingleAsync(Topology.RetryQueue);
        }
        Assert.Null(retryMsg);

        var found = await WaitForTableRowAsync("SELECT COUNT(*) FROM poisoned_detections", timeoutMs: 15000);
        Assert.True(found, "Expected poisoned_detections row without any retry cycle");
    }

    private static string CreateInvalidProtobufEnvelopeJson(string suffix, out string eventId)
    {
        eventId = Guid.NewGuid().ToString("N");
        var envelope = new
        {
            eventType = "VehicleDetected.v1",
            eventId,
            idempotencyKey = Guid.NewGuid().ToString("D"),
            producerId = "failure-test",
            correlationId = Guid.NewGuid().ToString("D"),
            schemaVersion = 1,
            occurredAt = DateTime.UtcNow,
            payload = Convert.ToBase64String([0xDE, 0xAD, 0xBE, 0xEF]),
            contentType = "application/x-protobuf"
        };
        return JsonSerializer.Serialize(envelope);
    }

    private static string CreateEmptyCameraIdEnvelopeJson(string suffix, out string eventId)
    {
        eventId = Guid.NewGuid().ToString("N");
        var detection = new VehicleDetection
        {
            EventId = eventId,
            CameraId = "",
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
            idempotencyKey = Guid.NewGuid().ToString("D"),
            producerId = "failure-test",
            correlationId = Guid.NewGuid().ToString("D"),
            schemaVersion = 1,
            occurredAt = DateTime.UtcNow,
            payload = Convert.ToBase64String(payload),
            contentType = "application/x-protobuf"
        };
        return JsonSerializer.Serialize(envelope);
    }

    private async Task<BasicGetResult?> ConsumeSingleAsync(string queue)
    {
        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        return await channel.BasicGetAsync(queue, autoAck: true);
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
