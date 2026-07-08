using System.Text;
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Traffic.Core.Messages;
using Traffic.Core.Messaging;
using Testcontainers.RabbitMq;

namespace Traffic.Integration.Tests;

public class RabbitMqIntegrationTests : IAsyncLifetime
{
    private const string RmqUser = "test-user";
    private const string RmqPass = "test-password";

    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder()
        .WithImage("rabbitmq:3-management")
        .WithUsername(RmqUser)
        .WithPassword(RmqPass)
        .Build();

    private IConnection _connection = null!;
    private IChannel _channel = null!;

    public async Task InitializeAsync()
    {
        await _rabbitMq.StartAsync();

        var factory = new ConnectionFactory { HostName = _rabbitMq.Hostname, Port = _rabbitMq.GetMappedPublicPort(5672), UserName = RmqUser, Password = RmqPass };
        _connection = await factory.CreateConnectionAsync();
        _channel = await _connection.CreateChannelAsync();

        await _channel.ExchangeDeclareAsync(exchange: Topology.DlxExchange, type: ExchangeType.Direct, durable: true);
        await _channel.QueueDeclareAsync(queue: Topology.DlxQueue, durable: true, exclusive: false, autoDelete: false);
        await _channel.QueueBindAsync(queue: Topology.DlxQueue, exchange: Topology.DlxExchange, routingKey: Topology.DlxRoutingKey);

        var mainQueueArgs = new Dictionary<string, object?>
        {
            { "x-dead-letter-exchange", Topology.DlxExchange },
            { "x-dead-letter-routing-key", Topology.DlxRoutingKey }
        };

        await _channel.ExchangeDeclareAsync(exchange: Topology.MainExchange, type: ExchangeType.Direct, durable: true);
        await _channel.QueueDeclareAsync(queue: Topology.MainQueue, durable: true, exclusive: false, autoDelete: false, arguments: mainQueueArgs);
        await _channel.QueueBindAsync(queue: Topology.MainQueue, exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey);
    }

    public async Task DisposeAsync()
    {
        if (_channel != null) await _channel.CloseAsync();
        if (_connection != null) await _connection.CloseAsync();
        await _rabbitMq.DisposeAsync();
    }

    [Fact]
    public async Task PublishAndConsume_EventEnvelope()
    {
        var envelope = new EventEnvelope
        {
            EventType = "VehicleDetected.v1",
            EventId = "rmq-evt-001",
            IdempotencyKey = Guid.NewGuid().ToString(),
            ProducerId = "integration-test",
            CorrelationId = Guid.NewGuid().ToString(),
            OccurredAt = DateTime.UtcNow,
            Payload = [10, 20, 30],
            ContentType = "application/x-protobuf"
        };

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope));
        var props = new BasicProperties { Persistent = true };
        await _channel.BasicPublishAsync(exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, mandatory: false, basicProperties: props, body: body);

        var tcs = new TaskCompletionSource<EventEnvelope>();
        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += async (model, ea) =>
        {
            var json = Encoding.UTF8.GetString(ea.Body.ToArray());
            var received = JsonSerializer.Deserialize<EventEnvelope>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (received != null)
                tcs.TrySetResult(received);
            await _channel.BasicAckAsync(ea.DeliveryTag, false);
        };

        await _channel.BasicConsumeAsync(queue: Topology.MainQueue, autoAck: false, consumer: consumer);

        var result = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(envelope.EventId, result.EventId);
        Assert.Equal(envelope.IdempotencyKey, result.IdempotencyKey);
        Assert.Equal(envelope.ProducerId, result.ProducerId);
        Assert.Equal(envelope.Payload, result.Payload);
    }

    [Fact]
    public async Task RejectedMessage_GoesToDeadLetterQueue()
    {
        var body = Encoding.UTF8.GetBytes("{\"test\":\"dlq-test\"}");
        var props = new BasicProperties { Persistent = true };
        await _channel.BasicPublishAsync(exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, mandatory: false, basicProperties: props, body: body);

        var dlqTcs = new TaskCompletionSource<string>();
        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += async (model, ea) =>
        {
            dlqTcs.TrySetResult(Encoding.UTF8.GetString(ea.Body.ToArray()));
            await _channel.BasicAckAsync(ea.DeliveryTag, false);
        };
        await _channel.BasicConsumeAsync(queue: Topology.DlxQueue, autoAck: false, consumer: consumer);

        var mainConsumer = new AsyncEventingBasicConsumer(_channel);
        mainConsumer.ReceivedAsync += async (model, ea) =>
        {
            await _channel.BasicRejectAsync(ea.DeliveryTag, false);
        };
        await _channel.BasicConsumeAsync(queue: Topology.MainQueue, autoAck: false, consumer: mainConsumer);

        var result = await dlqTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("dlq-test", result);
    }
}
