using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RabbitMQ.Client;
using Traffic.Core.Interfaces;
using Traffic.Core.Messaging;
using Traffic.Core.Messages;

namespace Traffic.Ingestion.Proxy.Services
{
    public class RabbitMqTelemetryPublisher : ITelemetryPublisher, IAsyncDisposable
    {
        private readonly ConnectionFactory _factory;
        private IConnection? _connection;
        private IChannel? _channel;

        public RabbitMqTelemetryPublisher()
        {
            var host = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "rabbitmq";
            var portEnv = Environment.GetEnvironmentVariable("RABBITMQ_PORT");
            var port = portEnv != null && int.TryParse(portEnv, out var p) ? p : 5672;
            var user = Environment.GetEnvironmentVariable("RABBITMQ_USER") ?? "guest";
            var pass = Environment.GetEnvironmentVariable("RABBITMQ_PASS") ?? "guest";
            _factory = new ConnectionFactory { HostName = host, Port = port, UserName = user, Password = pass };
        }

        private async Task EnsureConnectedAsync()
        {
            if (_channel is { IsOpen: true }) return;

            _connection = await _factory.CreateConnectionAsync();
            _channel = await _connection.CreateChannelAsync();

            var mainQueueArguments = new Dictionary<string, object?>
            {
                { "x-dead-letter-exchange", Topology.DlxExchange },
                { "x-dead-letter-routing-key", Topology.DlxRoutingKey }
            };

            await _channel.ExchangeDeclareAsync(exchange: Topology.MainExchange, type: ExchangeType.Direct, durable: true);

            await _channel.QueueDeclareAsync(
                queue: Topology.MainQueue,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: mainQueueArguments);

            await _channel.QueueBindAsync(queue: Topology.MainQueue, exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey);
        }

        public async Task PublishAsync(EventEnvelope envelope)
        {
            await EnsureConnectedAsync();

            string json = JsonSerializer.Serialize(envelope);
            var body = Encoding.UTF8.GetBytes(json);

            var properties = new BasicProperties
            {
                Persistent = true,
                Headers = new Dictionary<string, object?>()
            };

            var activity = Activity.Current;
            if (activity?.Id != null)
            {
                properties.Headers["traceparent"] = activity.Id;
            }

            await _channel!.BasicPublishAsync(
                exchange: Topology.MainExchange,
                routingKey: Topology.MainRoutingKey,
                mandatory: false,
                basicProperties: properties,
                body: body);
        }

        public async ValueTask DisposeAsync()
        {
            if (_channel != null) await _channel.CloseAsync();
            if (_connection != null) await _connection.CloseAsync();
        }
    }
}
