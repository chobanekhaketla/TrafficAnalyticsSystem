using System;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RabbitMQ.Client;
using Traffic.Core.Interfaces;
using Traffic.Core.Models;

namespace Traffic.Ingestion.Proxy.Services
{
    public class RabbitMqTelemetryPublisher : ITelemetryPublisher, IAsyncDisposable
    {
        private readonly ConnectionFactory _factory;
        private IConnection? _connection;
        private IChannel? _channel;
        private const string ExchangeName = "traffic.telemetry.exchange";
        private const string RoutingKey = "telemetry.raw";

        public RabbitMqTelemetryPublisher()
        {
            _factory = new ConnectionFactory() { HostName = "localhost" };
        }

        private async Task EnsureConnectedAsync()
        {
            // If the channel is already open and running, bypass initialization
            if (_channel is { IsOpen: true }) return;

            // In v7.x, creation and topology mapping are completely async task operations
            _connection = await _factory.CreateConnectionAsync();
            _channel = await _connection.CreateChannelAsync();

            await _channel.ExchangeDeclareAsync(exchange: ExchangeName, type: ExchangeType.Direct, durable: true);
            await _channel.QueueDeclareAsync(queue: "telemetry.processing.queue", durable: true, exclusive: false, autoDelete: false);
            await _channel.QueueBindAsync(queue: "telemetry.processing.queue", exchange: ExchangeName, routingKey: RoutingKey);
        }

        public async Task PublishAsync(VehicleDetection detection)
        {
            await EnsureConnectedAsync();

            string jsonPayload = JsonSerializer.Serialize(detection);
            var body = Encoding.UTF8.GetBytes(jsonPayload);

            // In v7.x, instantiate BasicProperties directly rather than calling CreateBasicProperties()
            var properties = new BasicProperties
            {
                Persistent = true
            };

            await _channel!.BasicPublishAsync(
                exchange: ExchangeName,
                routingKey: RoutingKey,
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