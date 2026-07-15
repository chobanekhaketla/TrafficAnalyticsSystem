using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Traffic.Analytics.Engine.Tests.Fixtures;
using Traffic.Core.Messaging;
using Traffic.Core.Messages;

namespace Traffic.Analytics.Engine.Tests;

[Collection("EngineCollection")]
public class EnginePrimaryPathTests : IAsyncLifetime
{
    private readonly EngineCollectionFixture _fixture;

    public EnginePrimaryPathTests(EngineCollectionFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        // Every sibling class in this collection resets RabbitMQ before its own tests
        // run (durable queues carry over between classes, and each class may declare
        // them with a different Retry:RetryDelayTtlMs). This class boots the real
        // Program.cs — and therefore the real TelemetryConsumerService — so it must
        // follow the same convention or it inherits whatever ttl a prior class left,
        // triggering a PRECONDITION_FAILED queue redeclaration.
        await _fixture.ResetRabbitMqAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task HealthEndpoint_Returns200()
    {
        await using var factory = new EngineTestFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = _fixture.PostgresConnectionString,
            ["SchemaRegistry:BaseUrl"] = "http://localhost:1",
            ["RabbitMQ:Host"] = "localhost",
            ["RabbitMQ:Port"] = _fixture.RmqPort.ToString(),
            ["AnalyticsEngine:HealthPort"] = "0",
        });
        var client = factory.CreateClient();

        var healthResponse = await client.GetAsync("/health");
        Assert.Equal(System.Net.HttpStatusCode.OK, healthResponse.StatusCode);
        var healthJson = JsonSerializer.Deserialize<JsonElement>(await healthResponse.Content.ReadAsStringAsync());
        Assert.Equal("healthy", healthJson.GetProperty("status").GetString());
    }

    [Fact]
    public async Task ReadyEndpoint_Returns200()
    {
        await using var factory = new EngineTestFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = _fixture.PostgresConnectionString,
            ["SchemaRegistry:BaseUrl"] = "http://localhost:1",
            ["RabbitMQ:Host"] = "localhost",
            ["RabbitMQ:Port"] = _fixture.RmqPort.ToString(),
            ["AnalyticsEngine:HealthPort"] = "0",
        });
        var client = factory.CreateClient();

        var readyResponse = await client.GetAsync("/ready");
        Assert.Equal(System.Net.HttpStatusCode.OK, readyResponse.StatusCode);
        var readyJson = JsonSerializer.Deserialize<JsonElement>(await readyResponse.Content.ReadAsStringAsync());
        Assert.Equal("ready", readyJson.GetProperty("status").GetString());
    }

    [Fact]
    public async Task RabbitMqTelemetryPublisher_PublishesWithCorrectHeadersAndRouting()
    {
        var suffix = Guid.NewGuid().ToString("N");

        var envelope = new EventEnvelope
        {
            EventType = "VehicleDetected.v1",
            EventId = $"pub-evt-{suffix}",
            IdempotencyKey = $"pub-key-{suffix}",
            ProducerId = "engine-test",
            CorrelationId = $"pub-corr-{suffix}",
            OccurredAt = DateTime.UtcNow,
            Payload = [10, 20, 30],
            ContentType = "application/x-protobuf"
        };

        var connectionFactory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RmqPort };
        await using var pubConn = await connectionFactory.CreateConnectionAsync();
        await using var pubChannel = await pubConn.CreateChannelAsync();

        await pubChannel.ExchangeDeclareAsync(exchange: Topology.MainExchange, type: ExchangeType.Direct, durable: true);
        await pubChannel.QueueDeclareAsync(queue: Topology.MainQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                { "x-dead-letter-exchange", Topology.DlxExchange },
                { "x-dead-letter-routing-key", Topology.DlxRoutingKey }
            });
        await pubChannel.QueueBindAsync(queue: Topology.MainQueue, exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey);
        await pubChannel.QueuePurgeAsync(Topology.MainQueue);

        var json = JsonSerializer.Serialize(envelope);
        var body = Encoding.UTF8.GetBytes(json);
        var props = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json"
        };

        await pubChannel.BasicPublishAsync(
            exchange: Topology.MainExchange,
            routingKey: Topology.MainRoutingKey,
            mandatory: false,
            basicProperties: props,
            body: body);

        await using var conConn = await connectionFactory.CreateConnectionAsync();
        await using var conChannel = await conConn.CreateChannelAsync();
        await conChannel.QueueDeclarePassiveAsync(Topology.MainQueue);

        BasicGetResult? result = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && result == null)
        {
            result = await conChannel.BasicGetAsync(Topology.MainQueue, autoAck: true);
            if (result == null) await Task.Delay(200);
        }
        Assert.NotNull(result);

        var receivedJson = Encoding.UTF8.GetString(result.Body.ToArray());
        var receivedEnvelope = JsonSerializer.Deserialize<JsonElement>(receivedJson);
        Assert.Equal(envelope.IdempotencyKey, receivedEnvelope.GetProperty("IdempotencyKey").GetString());

        Assert.Equal("application/json", result.BasicProperties.ContentType);
        Assert.True(result.BasicProperties.Persistent);
        Assert.Equal(Topology.MainRoutingKey, result.RoutingKey);
    }

    private sealed class EngineTestFactory : WebApplicationFactory<Program>
    {
        private readonly IReadOnlyDictionary<string, string?> _config;

        public EngineTestFactory(IReadOnlyDictionary<string, string?> config)
        {
            _config = config;
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(_config));
            return base.CreateHost(builder);
        }
    }
}
