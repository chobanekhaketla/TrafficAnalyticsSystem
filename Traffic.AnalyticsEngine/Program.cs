using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Traffic.Core.Models;

namespace Traffic.AnalyticsEngine
{
    internal class Program
    {
        private const string QueueName = "telemetry.processing.queue"; // Must match Ingestion Proxy configuration

        private static async Task Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            Console.ForegroundColor = ConsoleColor.Magenta;
            Console.WriteLine("=====================================================");
            Console.WriteLine("     TRAFFIC ANALYTICS ENGINE CONSUMER ONLINE        ");
            Console.WriteLine("=====================================================");
            Console.ResetColor();

            // 1. Establish asynchronous connection to local RabbitMQ broker
            var factory = new ConnectionFactory() { HostName = "localhost" };
            using var connection = await factory.CreateConnectionAsync();
            using var channel = await connection.CreateChannelAsync();

            // 2. Ensure the queue exists (idempotent asynchronous declaration)
            await channel.QueueDeclareAsync(
                queue: QueueName,
                durable: true,      // Survives broker restarts
                exclusive: false,
                autoDelete: false,
                arguments: null);

            // 3. Quality of Service (QoS) - Don't dispatch new messages until previous ones are acknowledged
            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false);

            Console.WriteLine($"[SYSTEM] Subscribed to queue: '{QueueName}'. Waiting for telemetry data...\n");

            // 4. Set up the modern async event-driven consumer
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (model, ea) =>
            {
                byte[] body = ea.Body.ToArray();
                string jsonPayload = Encoding.UTF8.GetString(body);

                try
                {
                    // 5. Deserialize the telemetry JSON payload back into the core model
                    var detection = JsonSerializer.Deserialize<VehicleDetection>(jsonPayload);

                    if (detection != null)
                    {
                        Console.ForegroundColor = ConsoleColor.DarkCyan;
                        Console.Write($"[{DateTime.Now:HH:mm:ss}] 📨 [CONSUMED] ");
                        Console.ResetColor();

                        Console.WriteLine($"Cam: {detection.CameraId} | Type: {detection.VehicleType.ToUpper()} | Conf: {detection.Confidence * 100}% | Event ID: {detection.EventId}");
                    }

                    // 6. Asynchronous Manual Acknowledgment
                    await channel.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"\n[ERROR] Failed to process message: {ex.Message}");
                    Console.ResetColor();

                    // Asynchronous Negative Acknowledgment
                    await channel.BasicRejectAsync(deliveryTag: ea.DeliveryTag, requeue: false);
                }
            };

            // 7. Start listening to the queue asynchronously
            await channel.BasicConsumeAsync(
                queue: QueueName,
                autoAck: false, // Must be false since we are manually acknowledging via BasicAckAsync above
                consumer: consumer);

            Console.WriteLine("Press [Ctrl+C] to exit the consumer application.");

            // Keep the console process alive listening to events safely
            var quitEvent = new ManualResetEvent(false);
            Console.CancelKeyPress += (sender, e) => {
                Console.WriteLine("\n[SYSTEM] Shutting down consumer engine cleanly...");
                e.Cancel = true;
                quitEvent.Set();
            };

            await Task.Run(() => quitEvent.WaitOne());
        }
    }
}