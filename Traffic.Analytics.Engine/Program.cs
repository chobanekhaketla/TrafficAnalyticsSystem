using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Traffic.Core.Models;

namespace Traffic.Analytics.Engine
{
    internal class Program
    {
        private const string QueueName = "telemetry.processing.queue";
        private const string DeadLetterQueueName = "telemetry.dead-letter.queue";
        private static readonly string DbConnectionString = Environment.GetEnvironmentVariable("DB_CONNECTION") 
            ?? "Host=db;Database=TrafficDb;Username=admin;Password=REDACTED_DB_PASSWORD;TrustServerCertificate=True";
        private static async Task Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            Console.ForegroundColor = ConsoleColor.Magenta;
            Console.WriteLine("=====================================================");
            Console.WriteLine("   TRAFFIC ANALYTICS ENGINE WITH UNIFIED DLQ AUDIT  ");
            Console.WriteLine("=====================================================");
            Console.ResetColor();

            // 1. Establish connection and channels
            var factory = new ConnectionFactory() { HostName = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "rabbitmq" };
            using var connection = await factory.CreateConnectionAsync();

            // It's best practice to give concurrent tasks their own channel lanes
            using var mainChannel = await connection.CreateChannelAsync();
            using var dlqChannel = await connection.CreateChannelAsync();

            // 🔥 --- DEAD LETTER INFRASTRUCTURE SETUP ---
            string dlxExchange = "telemetry.dead-letter.exchange";
            string deadLetterRoutingKey = "dead-letter-poison";

            await mainChannel.ExchangeDeclareAsync(exchange: dlxExchange, type: ExchangeType.Direct, durable: true);
            await mainChannel.QueueDeclareAsync(queue: DeadLetterQueueName, durable: true, exclusive: false, autoDelete: false);
            await mainChannel.QueueBindAsync(queue: DeadLetterQueueName, exchange: dlxExchange, routingKey: deadLetterRoutingKey);

            var mainQueueArguments = new Dictionary<string, object?>
            {
                { "x-dead-letter-exchange", dlxExchange },
                { "x-dead-letter-routing-key", deadLetterRoutingKey }
            };
            // --------------------------------------------

            // 2. Ensure main queue setup matches
            await mainChannel.QueueDeclareAsync(
                queue: QueueName,
                 durable: true,
                 exclusive: false,
                 autoDelete: false,
                 arguments: mainQueueArguments);

            await mainChannel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false);
            await dlqChannel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false);

            Console.WriteLine($"[SYSTEM] Active: Fast-track pipeline listening on '{QueueName}'");
            Console.WriteLine($"[SYSTEM] Active: Poison registry listening on '{DeadLetterQueueName}'\n");

            // =================================================================
            // TRACK A: THE MAIN FAST-TRACK TELEMETRY CONSUMER
            // =================================================================
            var mainConsumer = new AsyncEventingBasicConsumer(mainChannel);
            mainConsumer.ReceivedAsync += async (model, ea) =>
            {
                byte[] body = ea.Body.ToArray();
                string jsonPayload = Encoding.UTF8.GetString(body);

                try
                {
                    // Configuration options to ignore case discrepancies on the wire
                    var options = new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    };

                    // Fed serialization rules into the deserialization machine
                    var detection = JsonSerializer.Deserialize<VehicleDetection>(jsonPayload, options);

                    // 🚨 MODIFIED: Explicit Domain Validation Rule
                    // Catches cases where valid JSON syntax contains empty data fields that break business rules.
                    if (detection == null || string.IsNullOrWhiteSpace(detection.CameraId) || string.IsNullOrWhiteSpace(detection.EventId))
                    {
                        throw new JsonException("Schema integration mismatch: Missing structural domain keys (CameraId or EventId).");
                    }

                    await SaveDetectionToDatabaseAsync(detection);

                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.Write($"[{DateTime.Now:HH:mm:ss}] 💾 [STORED] ");
                    Console.ResetColor();
                    Console.WriteLine($"Cam: {detection.CameraId} | Type: {detection.VehicleType.ToUpper()} committed to TrafficDb.");

                    await mainChannel.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"\n[{DateTime.Now:HH:mm:ss}] ⚠️ [PIPELINE ERROR] {ex.Message}");
                    Console.WriteLine($"[QUARANTINE] Kicking poisoned message over to Dead Letter Queue...");
                    Console.ResetColor();

                    // Requeue false routes it straight into the Dead Letter Exchange
                    await mainChannel.BasicRejectAsync(deliveryTag: ea.DeliveryTag, requeue: false);
                }
            };

            await mainChannel.BasicConsumeAsync(queue: QueueName, autoAck: false, consumer: mainConsumer);


            // =================================================================
            // TRACK B: THE DEAD LETTER QUEUE AUDITOR (Drains the DLQ into Table)
            // =================================================================
            var dlqConsumer = new AsyncEventingBasicConsumer(dlqChannel);
            dlqConsumer.ReceivedAsync += async (model, ea) =>
            {
                try
                {
                    byte[] body = ea.Body.ToArray();
                    string rawJson = Encoding.UTF8.GetString(body);

                    // Attempt to extract the failure tracking reason directly from the message metadata header
                    string exceptionMsg = "Data structural deserialization crash";
                    if (ea.BasicProperties.Headers != null && ea.BasicProperties.Headers.ContainsKey("x-first-death-reason"))
                    {
                        var bytes = ea.BasicProperties.Headers["x-first-death-reason"] as byte[];
                        if (bytes != null) exceptionMsg = Encoding.UTF8.GetString(bytes);
                    }

                    // Direct raw Npgsql write
                    await SavePoisonedDetectionToDatabaseAsync(rawJson, exceptionMsg);

                    Console.ForegroundColor = ConsoleColor.DarkYellow;
                    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 🛡️ [DLQ REGISTRY AUDIT LOGGED] Saved poisoned payload to database via Npgsql.");
                    Console.ResetColor();

                    // Acknowledge the message out of the DLQ so the broker stays clean
                    await dlqChannel.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.DarkRed;
                    Console.WriteLine($"[DLQ CRITICAL FAILURE] Couldn't audit write raw payload: {ex.Message}");
                    Console.ResetColor();
                }
            };

            await dlqChannel.BasicConsumeAsync(queue: DeadLetterQueueName, autoAck: false, consumer: dlqConsumer);


            Console.WriteLine("Press [Ctrl+C] to exit the consumer application.");

            var quitEvent = new ManualResetEvent(false);
            Console.CancelKeyPress += (sender, e) => {
                Console.WriteLine("\n[SYSTEM] Shutting down consumer engine cleanly...");
                e.Cancel = true;
                quitEvent.Set();
            };

            await Task.Run(() => quitEvent.WaitOne());
        }

        // 💾 Standard vehicle tracking insertion channel
        private static async Task SaveDetectionToDatabaseAsync(VehicleDetection detection)
        {
            const string insertSql = @"
                INSERT INTO VehicleDetections 
                (EventId, CameraId, Timestamp, VehicleType, Confidence, TripwireId, BboxX, BboxY, BboxWidth, BboxHeight) 
                VALUES 
                (@EventId, @CameraId, @Timestamp, @VehicleType, @Confidence, @TripwireId, @BboxX, @BboxY, @BboxWidth, @BboxHeight);";

            await using var dataSource = NpgsqlDataSource.Create(DbConnectionString);
            await using var command = dataSource.CreateCommand(insertSql);

            command.Parameters.AddWithValue("@EventId", detection.EventId);
            command.Parameters.AddWithValue("@CameraId", detection.CameraId);
            command.Parameters.AddWithValue("@Timestamp", detection.Timestamp);
            command.Parameters.AddWithValue("@VehicleType", detection.VehicleType);
            command.Parameters.AddWithValue("@Confidence", detection.Confidence);
            command.Parameters.AddWithValue("@TripwireId", detection.TripwireId);
            command.Parameters.AddWithValue("@BboxX", detection.BoundingBox.X);
            command.Parameters.AddWithValue("@BboxY", detection.BoundingBox.Y);
            command.Parameters.AddWithValue("@BboxWidth", detection.BoundingBox.Width);
            command.Parameters.AddWithValue("@BboxHeight", detection.BoundingBox.Height);

            await command.ExecuteNonQueryAsync();
        }

        // 🛡️ Raw string / corrupted JSON poison registry insertion channel
        private static async Task SavePoisonedDetectionToDatabaseAsync(string rawPayload, string exceptionMessage)
        {
            const string insertSql = @"
                INSERT INTO poisoned_detections (id, raw_payload, exception_message, quarantined_at) 
                VALUES (@id, @raw_payload, @exception_message, @quarantined_at);";

            await using var dataSource = NpgsqlDataSource.Create(DbConnectionString);
            await using var command = dataSource.CreateCommand(insertSql);

            command.Parameters.AddWithValue("@id", Guid.NewGuid());
            command.Parameters.AddWithValue("@raw_payload", rawPayload);
            command.Parameters.AddWithValue("@exception_message", exceptionMessage);
            command.Parameters.AddWithValue("@quarantined_at", DateTime.UtcNow);

            await command.ExecuteNonQueryAsync();
        }
    }
}