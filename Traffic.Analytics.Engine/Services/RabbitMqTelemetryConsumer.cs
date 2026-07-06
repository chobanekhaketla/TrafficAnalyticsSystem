using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Traffic.Core.Models;

namespace Traffic.Analytics.Engine.Services
{
    public class RabbitMqTelemetryConsumer : BackgroundService
    {
        private readonly VehicleAnalyticsProcessor _analyticsProcessor;
        private readonly ConnectionFactory _factory;
        private IConnection? _connection;
        private IChannel? _channel;
        private const string QueueName = "telemetry.processing.queue";

        public RabbitMqTelemetryConsumer(VehicleAnalyticsProcessor analyticsProcessor)
        {
            _analyticsProcessor = analyticsProcessor;
            _factory = new ConnectionFactory() { HostName = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "rabbitmq" };
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Fully async handshake with your background Windows broker service
            _connection = await _factory.CreateConnectionAsync(stoppingToken);
            _channel = await _connection.CreateChannelAsync(cancellationToken: stoppingToken);

            await _channel.QueueDeclareAsync(queue: QueueName, durable: true, exclusive: false, autoDelete: false, cancellationToken: stoppingToken);

            // Using Async consumer for non-blocking asynchronous event processing
            var consumer = new AsyncEventingBasicConsumer(_channel);

            // Wire up to the async version of the reception handler
            consumer.ReceivedAsync += async (model, ea) =>
            {
                var body = ea.Body.ToArray();
                var message = Encoding.UTF8.GetString(body);

                try
                {
                    var detection = JsonSerializer.Deserialize<VehicleDetection>(message);

                    if (detection != null)
                    {
                        _analyticsProcessor.ProcessDetection(detection);
                    }

                    // Awaitable explicit acknowledgement
                    await _channel.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);
                }
                catch (Exception)
                {
                    // Awaitable explicit failure processing rejection
                    await _channel.BasicNackAsync(deliveryTag: ea.DeliveryTag, multiple: false, requeue: true);
                }
            };

            await _channel.BasicConsumeAsync(queue: QueueName, autoAck: false, consumer: consumer, cancellationToken: stoppingToken);

            // Keeps our background thread safely alive until the web application environment tells it to stop
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            if (_channel != null) await _channel.CloseAsync(cancellationToken);
            if (_connection != null) await _connection.CloseAsync(cancellationToken);
            await base.StopAsync(cancellationToken);
        }
    }
}