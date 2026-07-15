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
public class RetryPathTests : IAsyncLifetime
{
    private readonly EngineCollectionFixture _fixture;
    private IHost _consumerHost = null!;

    public RetryPathTests(EngineCollectionFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await _fixture.ResetRabbitMqAsync();
        await _fixture.ResetPostgresAsync();
        await _fixture.SetWireMockStubAsync(503);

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
    public async Task TransientFailure_RepublishesToRetryQueue_WithIncrementingRetryCount()
    {
        var eventId = await PublishTestMessageAsync();

        BasicGetResult? retryMsg = null;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && retryMsg == null)
        {
            await Task.Delay(200);
            retryMsg = await ConsumeSingleAsync(Topology.RetryQueue);
        }

        Assert.NotNull(retryMsg);
        if (retryMsg.BasicProperties.Headers?.TryGetValue("x-retry-count", out var val) == true)
        {
            var retryCount = val switch { int i => i, long l => (int)l, _ => 0 };
            Assert.Equal(1, retryCount);
        }
        else
        {
            Assert.Fail("Missing x-retry-count header");
        }
    }

    [Fact]
    public async Task AfterThreeRetries_RoutedToDeadLetterQueue()
    {
        var eventId = await PublishTestMessageAsync();

        var found = await WaitForTableRowAsync("SELECT COUNT(*) FROM poisoned_detections", timeoutMs: 60000);
        Assert.True(found, "Expected poisoned_detections row after 3 retry attempts exhausted");
    }

    [Fact]
    public async Task TraceparentHeaderSurvivesRetryHop()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var envelopeJson = CreateTestEnvelopeJson(suffix, out _, out _);
        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        var body = Encoding.UTF8.GetBytes(envelopeJson);
        var props = new BasicProperties
        {
            Persistent = true,
            Headers = new Dictionary<string, object?>
            {
                { "traceparent", "00-12345678901234567890123456789012-1234567890123456-01" }
            }
        };
        await channel.BasicPublishAsync(exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, mandatory: false, basicProperties: props, body: body);

        BasicGetResult? retryMsg = null;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && retryMsg == null)
        {
            await Task.Delay(200);
            retryMsg = await ConsumeSingleAsync(Topology.RetryQueue);
        }

        Assert.NotNull(retryMsg);
        var hasTraceparent = retryMsg.BasicProperties.Headers?.ContainsKey("traceparent") == true;
        Assert.True(hasTraceparent, "Expected traceparent header on retry queue message");
    }

    private async Task<string> PublishTestMessageAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var envelopeJson = CreateTestEnvelopeJson(suffix, out var eventId, out _);
        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();

        var body = Encoding.UTF8.GetBytes(envelopeJson);
        var props = new BasicProperties { Persistent = true };
        await channel.BasicPublishAsync(exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, mandatory: false, basicProperties: props, body: body);
        return eventId;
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
            producerId = "retry-test",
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

    private async Task<BasicGetResult?> ConsumeSingleAsync(string queue)
    {
        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        return await channel.BasicGetAsync(queue, autoAck: true);
    }
}
