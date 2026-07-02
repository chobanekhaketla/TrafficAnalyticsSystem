using System;
using System.Collections.Generic; // 🛠️ Required for Dictionary arguments
using System.Text;
using System.Threading.Tasks;
using RabbitMQ.Client;
using Traffic.Core.Interfaces;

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
            _factory = new ConnectionFactory() { HostName = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "rabbitmq" };
        }

        private async Task EnsureConnectedAsync()
        {
            // If the channel is already open and running, bypass initialization
            if (_channel is { IsOpen: true }) return;

            _connection = await _factory.CreateConnectionAsync();
            _channel = await _connection.CreateChannelAsync();

            // 🔥 --- MATCHING RESILIENT DLX TOPO CONFIGURATION ---
            string dlxExchange = "telemetry.dead-letter.exchange";
            string deadLetterRoutingKey = "dead-letter-poison";

            var mainQueueArguments = new Dictionary<string, object?>
            {
                { "x-dead-letter-exchange", dlxExchange },
                { "x-dead-letter-routing-key", deadLetterRoutingKey }
            };
            // -----------------------------------------------------

            await _channel.ExchangeDeclareAsync(exchange: ExchangeName, type: ExchangeType.Direct, durable: true);

            // Declare the main processing track passing the identical arguments mapping block
            await _channel.QueueDeclareAsync(
                queue: "telemetry.processing.queue",
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: mainQueueArguments);

            await _channel.QueueBindAsync(queue: "telemetry.processing.queue", exchange: ExchangeName, routingKey: RoutingKey);
        }

        // 🔄 MODIFIED: Changed parameter to accept the raw string directly from the proxy
        public async Task PublishAsync(string jsonPayload)
        {
            await EnsureConnectedAsync();

            // ✂️ REMOVED: JsonSerializer.Serialize logic is gone since we are already dealing with raw text
            var body = Encoding.UTF8.GetBytes(jsonPayload);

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