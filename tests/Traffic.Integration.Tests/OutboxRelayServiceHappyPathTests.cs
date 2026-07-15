// Verifies: Compatible schema rows in outbox are published to RabbitMQ and marked processed_at
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Moq;
using Npgsql;
using RabbitMQ.Client;
using Traffic.Core.Clients;
using Traffic.Core.Interfaces;
using Traffic.Core.Messages;
using Traffic.Core.Messaging;
using Traffic.Database.Migrations;
using Traffic.Ingestion.Proxy.Services;
using Traffic.Integration.Tests.Fixtures;
using Traffic.Integration.Tests.Helpers;

namespace Traffic.Integration.Tests;

[Collection("IntegrationCollection")]
public class OutboxRelayServiceHappyPathTests : IAsyncLifetime
{
    private readonly IntegrationCollectionFixture _fixture;
    private NpgsqlDataSource _dataSource = null!;

    public OutboxRelayServiceHappyPathTests(IntegrationCollectionFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        DbUpRunner.Run(_fixture.PostgresConnectionString);
        _dataSource = NpgsqlDataSource.Create(_fixture.PostgresConnectionString);
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _dataSource.DisposeAsync().AsTask();
    }

    [Fact]
    public async Task CompatibleSchema_PublishesToRabbitMqAndMarksProcessed()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid();
        var envelopeJson = CreateEnvelopeJson(suffix, out string eventId, out string idempotencyKey);
        await InsertOutboxRowAsync(id, envelopeJson);

        var schemaRegistry = new Mock<ISchemaRegistryClient>(MockBehavior.Strict);
        schemaRegistry.Setup(r => r.IsSchemaCompatibleAsync("VehicleDetected.v1", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SchemaCompatibilityResult.Compatible);

        var publisher = CreatePublisher();
        var logger = new Mock<ILogger<OutboxRelayService>>();
        var service = new OutboxRelayService(_dataSource, publisher, schemaRegistry.Object, logger.Object);

        var batchMethod = typeof(OutboxRelayService).GetMethod("ProcessBatchAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(batchMethod);
        await (Task)batchMethod.Invoke(service, [CancellationToken.None])!;

        await AsyncAssert.WaitAsync(async () =>
        {
            await using var conn = new NpgsqlConnection(_fixture.PostgresConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT processed_at IS NOT NULL FROM outbox_messages WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            var processed = (bool?)await cmd.ExecuteScalarAsync();
            return processed == true;
        }, $"Row {id} should have processed_at set");

        var message = await WaitForQueueMessageAsync(Topology.MainQueue, predicate: m => Encoding.UTF8.GetString(m.Body.Span).Contains(eventId), timeoutMs: 15000);
        Assert.NotNull(message);
        var bodyJson = Encoding.UTF8.GetString(message.Body.Span);
        var envelope = JsonSerializer.Deserialize<JsonElement>(bodyJson);
        Assert.Equal(eventId, envelope.GetProperty("EventId").GetString());
    }

    [Fact]
    public async Task ConfirmCorrectRoutingKeyAndEventId()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid();
        var envelopeJson = CreateEnvelopeJson(suffix, out string eventId, out string idempotencyKey);
        await InsertOutboxRowAsync(id, envelopeJson);

        var schemaRegistry = new Mock<ISchemaRegistryClient>(MockBehavior.Strict);
        schemaRegistry.Setup(r => r.IsSchemaCompatibleAsync("VehicleDetected.v1", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SchemaCompatibilityResult.Compatible);

        var publisher = CreatePublisher();
        var logger = new Mock<ILogger<OutboxRelayService>>();
        var service = new OutboxRelayService(_dataSource, publisher, schemaRegistry.Object, logger.Object);

        var batchMethod = typeof(OutboxRelayService).GetMethod("ProcessBatchAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(batchMethod);
        await (Task)batchMethod.Invoke(service, [CancellationToken.None])!;

        var message = await WaitForQueueMessageAsync(Topology.MainQueue, timeoutMs: 15000);
        Assert.NotNull(message);
        Assert.Equal(Topology.MainRoutingKey, message.RoutingKey);
        Assert.Equal(Topology.MainExchange, message.Exchange);

        var bodyJson = Encoding.UTF8.GetString(message.Body.Span);
        Assert.Contains(eventId, bodyJson);
        var envelope = JsonSerializer.Deserialize<JsonElement>(bodyJson);
        Assert.Equal(eventId, envelope.GetProperty("EventId").GetString());
        Assert.Equal(idempotencyKey, envelope.GetProperty("IdempotencyKey").GetString());
    }

    [Fact]
    public async Task MultiplePendingRows_AllProcessedInBatch()
    {
        const int rowCount = 4;
        var ids = new Guid[rowCount];
        var suffixes = new string[rowCount];
        var publishedEvents = new List<(string eventId, string idempotencyKey)>();

        for (int i = 0; i < rowCount; i++)
        {
            var suffix = Guid.NewGuid().ToString("N");
            suffixes[i] = suffix;
            ids[i] = Guid.NewGuid();
            var envelopeJson = CreateEnvelopeJson(suffix, out string eventId, out string idempotencyKey);
            publishedEvents.Add((eventId, idempotencyKey));
            await InsertOutboxRowAsync(ids[i], envelopeJson);
        }

        var schemaRegistry = new Mock<ISchemaRegistryClient>(MockBehavior.Strict);
        schemaRegistry.Setup(r => r.IsSchemaCompatibleAsync("VehicleDetected.v1", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SchemaCompatibilityResult.Compatible);

        var publisher = CreatePublisher();
        var logger = new Mock<ILogger<OutboxRelayService>>();
        var service = new OutboxRelayService(_dataSource, publisher, schemaRegistry.Object, logger.Object);

        var batchMethod = typeof(OutboxRelayService).GetMethod("ProcessBatchAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(batchMethod);
        await (Task)batchMethod.Invoke(service, [CancellationToken.None])!;

        await AsyncAssert.WaitAsync(async () =>
        {
            await using var conn = new NpgsqlConnection(_fixture.PostgresConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM outbox_messages WHERE processed_at IS NOT NULL";
            var processed = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return processed >= rowCount;
        }, $"Expected all {rowCount} rows to have processed_at set");

        int foundCount = 0;
        for (int i = 0; i < rowCount; i++)
        {
            var message = await WaitForQueueMessageAsync(Topology.MainQueue, predicate: m =>
            {
                var json = Encoding.UTF8.GetString(m.Body.Span);
                return json.Contains(publishedEvents[i].eventId);
            }, timeoutMs: 5000);
            if (message != null) foundCount++;
        }

        Assert.Equal(rowCount, foundCount);
    }

    private static string CreateEnvelopeJson(string suffix, out string eventId, out string idempotencyKey)
    {
        eventId = $"evt-{suffix}";
        idempotencyKey = Guid.NewGuid().ToString("D");
        var envelope = new
        {
            eventType = "VehicleDetected.v1",
            eventId,
            idempotencyKey,
            producerId = "happy-path-test",
            correlationId = Guid.NewGuid().ToString("D"),
            schemaVersion = 1,
            occurredAt = DateTime.UtcNow,
            payload = Convert.ToBase64String(new byte[] { 10, 20, 30 }),
            contentType = "application/x-protobuf"
        };
        return JsonSerializer.Serialize(envelope);
    }

    private async Task InsertOutboxRowAsync(Guid id, string envelopeJson)
    {
        await using var conn = new NpgsqlConnection(_fixture.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO outbox_messages (id, envelope_json, created_at, defer_count)
            VALUES (@id, @json, NOW(), 0)
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@json", envelopeJson);
        await cmd.ExecuteNonQueryAsync();
    }

    private ITelemetryPublisher CreatePublisher()
    {
        return new RabbitMqTestPublisher(
            _fixture.RabbitMqHost,
            _fixture.RabbitMqPort,
            _fixture.RabbitMqUsername,
            _fixture.RabbitMqPassword);
    }

    private async Task<BasicGetResult?> WaitForQueueMessageAsync(string queue, Func<BasicGetResult, bool>? predicate = null, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var factory = new ConnectionFactory
        {
            HostName = _fixture.RabbitMqHost,
            Port = _fixture.RabbitMqPort,
            UserName = _fixture.RabbitMqUsername,
            Password = _fixture.RabbitMqPassword
        };

        while (DateTime.UtcNow < deadline)
        {
            await using var conn = await factory.CreateConnectionAsync();
            await using var channel = await conn.CreateChannelAsync();
            var result = await channel.BasicGetAsync(queue, autoAck: true);
            if (result != null && (predicate == null || predicate(result)))
                return result;
            await Task.Delay(300);
        }
        return null;
    }

    private sealed class RabbitMqTestPublisher : ITelemetryPublisher
    {
        private readonly ConnectionFactory _factory;
        private IConnection? _connection;
        private IChannel? _channel;

        public RabbitMqTestPublisher(string host, int port, string user, string pass)
        {
            _factory = new ConnectionFactory
            {
                HostName = host,
                Port = port,
                UserName = user,
                Password = pass
            };
        }

        public async Task PublishAsync(EventEnvelope envelope)
        {
            if (_channel is not { IsOpen: true })
            {
                _connection = await _factory.CreateConnectionAsync();
                _channel = await _connection.CreateChannelAsync();

                var args = new Dictionary<string, object?>
                {
                    { "x-dead-letter-exchange", Topology.DlxExchange },
                    { "x-dead-letter-routing-key", Topology.DlxRoutingKey }
                };

                await _channel.ExchangeDeclareAsync(exchange: Topology.MainExchange, type: ExchangeType.Direct, durable: true);
                await _channel.QueueDeclareAsync(queue: Topology.MainQueue, durable: true, exclusive: false, autoDelete: false, arguments: args);
                await _channel.QueueBindAsync(queue: Topology.MainQueue, exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey);
            }

            var json = JsonSerializer.Serialize(envelope);
            var body = Encoding.UTF8.GetBytes(json);
            var props = new BasicProperties { Persistent = true };
            await _channel.BasicPublishAsync(exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, mandatory: false, basicProperties: props, body: body);
        }
    }
}
