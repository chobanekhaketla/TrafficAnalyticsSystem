using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Traffic.Analytics.Engine.Configuration;
using Traffic.Core.Clients;
using Traffic.Core.Messages;
using Traffic.Core.Messaging;
using Traffic.Core.Models;

namespace Traffic.Analytics.Engine.Services;

public class TelemetryConsumerService : BackgroundService
{
    private static readonly ActivitySource ActivitySource = new("Traffic.Analytics.Engine");

    private readonly NpgsqlDataSource _dataSource;
    private readonly IConnectionFactory _connectionFactory;
    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly ILogger<TelemetryConsumerService> _logger;
    private readonly int _retryTtlMs;

    public TelemetryConsumerService(
        NpgsqlDataSource dataSource,
        IConnectionFactory connectionFactory,
        ISchemaRegistryClient schemaRegistry,
        ILogger<TelemetryConsumerService> logger,
        IOptions<RetryOptions> retryOptions)
    {
        _dataSource = dataSource;
        _connectionFactory = connectionFactory;
        _schemaRegistry = schemaRegistry;
        _logger = logger;
        _retryTtlMs = retryOptions.Value.RetryDelayTtlMs;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Traffic Analytics Engine starting");

        await using var connection = await _connectionFactory.CreateConnectionAsync(stoppingToken);
        await using var mainChannel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
        await using var dlqChannel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

        await SetupInfrastructureAsync(mainChannel, stoppingToken);

        _logger.LogInformation("Active: Fast-track pipeline listening on {Queue}", Topology.MainQueue);
        _logger.LogInformation("Active: Poison registry listening on {Queue}", Topology.DlxQueue);

        StartMainConsumer(mainChannel, stoppingToken);
        StartDlqConsumer(dlqChannel, stoppingToken);

        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private async Task SetupInfrastructureAsync(IChannel mainChannel, CancellationToken ct)
    {
        await mainChannel.ExchangeDeclareAsync(exchange: Topology.DlxExchange, type: ExchangeType.Direct, durable: true, cancellationToken: ct);
        await mainChannel.QueueDeclareAsync(queue: Topology.DlxQueue, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await mainChannel.QueueBindAsync(queue: Topology.DlxQueue, exchange: Topology.DlxExchange, routingKey: Topology.DlxRoutingKey, cancellationToken: ct);

        var mainQueueArguments = new Dictionary<string, object?>
        {
            { "x-dead-letter-exchange", Topology.DlxExchange },
            { "x-dead-letter-routing-key", Topology.DlxRoutingKey }
        };

        await mainChannel.ExchangeDeclareAsync(exchange: Topology.RetryExchange, type: ExchangeType.Direct, durable: true, cancellationToken: ct);

        // IMPORTANT: MainExchange must be declared before RetryQueue because RetryQueue's
        // x-dead-letter-exchange references MainExchange. RabbitMQ rejects the queue argument
        // if the referenced exchange does not exist at declaration time.
        await mainChannel.ExchangeDeclareAsync(exchange: Topology.MainExchange, type: ExchangeType.Direct, durable: true, cancellationToken: ct);
        await mainChannel.QueueDeclareAsync(queue: Topology.MainQueue, durable: true, exclusive: false, autoDelete: false, arguments: mainQueueArguments, cancellationToken: ct);
        await mainChannel.QueueBindAsync(queue: Topology.MainQueue, exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, cancellationToken: ct);

        var retryQueueArguments = new Dictionary<string, object?>
        {
            { "x-message-ttl", (long)_retryTtlMs },
            { "x-dead-letter-exchange", Topology.MainExchange },
            { "x-dead-letter-routing-key", Topology.MainRoutingKey }
        };

        await mainChannel.QueueDeclareAsync(queue: Topology.RetryQueue, durable: true, exclusive: false, autoDelete: false, arguments: retryQueueArguments, cancellationToken: ct);
        await mainChannel.QueueBindAsync(queue: Topology.RetryQueue, exchange: Topology.RetryExchange, routingKey: Topology.RetryRoutingKey, cancellationToken: ct);
        await mainChannel.QueueBindAsync(queue: Topology.MainQueue, exchange: Topology.MainExchange, routingKey: Topology.MainRoutingKey, cancellationToken: ct);

        await mainChannel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, cancellationToken: ct);
    }

    private void StartMainConsumer(IChannel mainChannel, CancellationToken stoppingToken)
    {
        var mainConsumer = new AsyncEventingBasicConsumer(mainChannel);
        mainConsumer.ReceivedAsync += async (model, ea) =>
        {
            byte[] body = ea.Body.ToArray();
            string jsonPayload = Encoding.UTF8.GetString(body);

            try
            {
                var parentTraceId = ea.BasicProperties.Headers?.TryGetValue("traceparent", out var tp) == true
                    ? tp as string
                    : null;

                using var activity = ActivitySource.StartActivity("ProcessEnvelope", ActivityKind.Consumer);
                if (parentTraceId != null)
                {
                    activity?.SetParentId(parentTraceId);
                }

                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var envelope = JsonSerializer.Deserialize<EventEnvelope>(jsonPayload, options);
                if (envelope == null || string.IsNullOrWhiteSpace(envelope.IdempotencyKey))
                {
                    throw new JsonException("Invalid or missing EventEnvelope");
                }

                var compatibility = await _schemaRegistry.IsSchemaCompatibleAsync(envelope.EventType, envelope.SchemaVersion);
                if (compatibility == SchemaCompatibilityResult.Unreachable)
                {
                    _logger.LogWarning("Schema Registry unreachable for {EventType} v{Version}, will retry", envelope.EventType, envelope.SchemaVersion);
                    throw new InvalidOperationException($"Schema Registry unreachable for {envelope.EventType} v{envelope.SchemaVersion}");
                }

                if (compatibility == SchemaCompatibilityResult.Incompatible)
                {
                    _logger.LogWarning("Schema {EventType} v{Version} not compatible, rejecting", envelope.EventType, envelope.SchemaVersion);
                    await mainChannel.BasicRejectAsync(deliveryTag: ea.DeliveryTag, requeue: false);
                    return;
                }

                if (!await TryClaimIdempotencyAsync(envelope))
                {
                    await mainChannel.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);
                    return;
                }

                VehicleDetection detection;
                try
                {
                    detection = VehicleDetection.Parser.ParseFrom(envelope.Payload);
                }
                catch
                {
                    throw new JsonException("Payload is not a valid VehicleDetection protobuf");
                }

                if (string.IsNullOrWhiteSpace(detection.CameraId) || string.IsNullOrWhiteSpace(detection.EventId))
                {
                    throw new JsonException("Domain validation failed: missing required field (CameraId or EventId).");
                }

                await SaveDetectionToDatabaseAsync(detection, envelope.ProducerId);

                _logger.LogInformation("STORED - Cam: {CameraId} | Type: {VehicleType}", detection.CameraId, detection.VehicleType.ToString().ToUpperInvariant());

                await mainChannel.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);
            }
            catch (JsonException ex)
            {
                // Permanently malformed message (bad envelope, bad protobuf, failed domain
                // validation) — the payload never changes, so retrying can never succeed.
                // Reject straight to the DLQ instead of cycling through the retry queue.
                _logger.LogError(ex, "Poison message, sending directly to DLQ: {Message}", ex.Message);
                await mainChannel.BasicRejectAsync(deliveryTag: ea.DeliveryTag, requeue: false);
            }
            catch (Exception ex)
            {
                int retryCount = 0;
                if (ea.BasicProperties.Headers != null && ea.BasicProperties.Headers.TryGetValue("x-retry-count", out var val))
                {
                    retryCount = val switch
                    {
                        int i => i,
                        long l => (int)l,
                        _ => 0
                    };
                }

                if (retryCount < 3)
                {
                    _logger.LogWarning(ex, "Processing failed, retry {RetryCount}/3", retryCount + 1);

                    await mainChannel.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);

                    var retryHeaders = new Dictionary<string, object?>
                    {
                        { "x-retry-count", retryCount + 1 }
                    };

                    if (ea.BasicProperties.Headers?.TryGetValue("traceparent", out var tp) == true)
                    {
                        retryHeaders["traceparent"] = tp;
                    }

                    var retryProps = new BasicProperties
                    {
                        Persistent = true,
                        Headers = retryHeaders
                    };

                    await mainChannel.BasicPublishAsync(
                        exchange: Topology.RetryExchange,
                        routingKey: Topology.RetryRoutingKey,
                        mandatory: false,
                        basicProperties: retryProps,
                        body: body);
                }
                else
                {
                    _logger.LogError(ex, "Pipeline error after {RetryCount} retries, message sent to DLQ", retryCount);
                    await mainChannel.BasicRejectAsync(deliveryTag: ea.DeliveryTag, requeue: false);
                }
            }
        };

        _ = mainChannel.BasicConsumeAsync(queue: Topology.MainQueue, autoAck: false, consumer: mainConsumer, cancellationToken: stoppingToken);
    }

    private void StartDlqConsumer(IChannel dlqChannel, CancellationToken stoppingToken)
    {
        var dlqConsumer = new AsyncEventingBasicConsumer(dlqChannel);
        dlqConsumer.ReceivedAsync += async (model, ea) =>
        {
            try
            {
                var parentTraceId = ea.BasicProperties.Headers?.TryGetValue("traceparent", out var tp) == true
                    ? tp as string
                    : null;

                using var activity = ActivitySource.StartActivity("ProcessDlqMessage", ActivityKind.Consumer);
                if (parentTraceId != null)
                {
                    activity?.SetParentId(parentTraceId);
                }

                byte[] body = ea.Body.ToArray();
                string rawJson = Encoding.UTF8.GetString(body);

                string exceptionMsg = "Data structural deserialization crash";
                if (ea.BasicProperties.Headers != null && ea.BasicProperties.Headers.ContainsKey("x-first-death-reason"))
                {
                    var bytes = ea.BasicProperties.Headers["x-first-death-reason"] as byte[];
                    if (bytes != null) exceptionMsg = Encoding.UTF8.GetString(bytes);
                }

                await SavePoisonedDetectionToDatabaseAsync(rawJson, exceptionMsg);

                _logger.LogWarning("DLQ registry audit logged: {ExceptionMessage}", exceptionMsg);

                await dlqChannel.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "DLQ critical failure: {Message}", ex.Message);
            }
        };

        _ = dlqChannel.BasicConsumeAsync(queue: Topology.DlxQueue, autoAck: false, consumer: dlqConsumer, cancellationToken: stoppingToken);
    }

    private async Task SaveDetectionToDatabaseAsync(VehicleDetection detection, string producerId)
    {
        const string insertSql = @"
            INSERT INTO VehicleDetections
            (EventId, CameraId, Timestamp, VehicleType, Confidence, TripwireId, BboxX, BboxY, BboxWidth, BboxHeight, ProducerId)
            VALUES
            (@EventId, @CameraId, @Timestamp, @VehicleType, @Confidence, @TripwireId, @BboxX, @BboxY, @BboxWidth, @BboxHeight, @ProducerId);";

        await using var command = _dataSource.CreateCommand(insertSql);

        command.Parameters.AddWithValue("@EventId", detection.EventId);
        command.Parameters.AddWithValue("@CameraId", detection.CameraId);
        command.Parameters.AddWithValue("@Timestamp", detection.Timestamp.ToDateTime());
        command.Parameters.AddWithValue("@VehicleType", detection.VehicleType.ToString());
        command.Parameters.AddWithValue("@Confidence", detection.Confidence);
        command.Parameters.AddWithValue("@TripwireId", detection.TripwireId);
        command.Parameters.AddWithValue("@BboxX", detection.BoundingBox.X);
        command.Parameters.AddWithValue("@BboxY", detection.BoundingBox.Y);
        command.Parameters.AddWithValue("@BboxWidth", detection.BoundingBox.Width);
        command.Parameters.AddWithValue("@BboxHeight", detection.BoundingBox.Height);
        command.Parameters.AddWithValue("@ProducerId", string.IsNullOrWhiteSpace(producerId) ? "unknown" : producerId);

        await command.ExecuteNonQueryAsync();
    }

    private async Task SavePoisonedDetectionToDatabaseAsync(string rawPayload, string exceptionMessage)
    {
        const string insertSql = @"
            INSERT INTO poisoned_detections (id, raw_payload, exception_message, quarantined_at) 
            VALUES (@id, @raw_payload, @exception_message, @quarantined_at);";

        await using var command = _dataSource.CreateCommand(insertSql);

        command.Parameters.AddWithValue("@id", Guid.NewGuid());
        command.Parameters.AddWithValue("@raw_payload", rawPayload);
        command.Parameters.AddWithValue("@exception_message", exceptionMessage);
        command.Parameters.AddWithValue("@quarantined_at", DateTime.UtcNow);

        await command.ExecuteNonQueryAsync();
    }

    private async Task<bool> TryClaimIdempotencyAsync(EventEnvelope envelope)
    {
        const string claimSql = @"
            INSERT INTO processed_events (idempotency_key, event_id, event_type, producer_id, produced_at)
            VALUES (@key, @eventId, @eventType, @producerId, @producedAt)
            ON CONFLICT (idempotency_key) DO NOTHING";

        await using var command = _dataSource.CreateCommand(claimSql);

        command.Parameters.AddWithValue("@key", NpgsqlDbType.Uuid, Guid.Parse(envelope.IdempotencyKey));
        command.Parameters.AddWithValue("@eventId", envelope.EventId);
        command.Parameters.AddWithValue("@eventType", envelope.EventType);
        command.Parameters.AddWithValue("@producerId", envelope.ProducerId);
        command.Parameters.AddWithValue("@producedAt", envelope.OccurredAt);

        int rows = await command.ExecuteNonQueryAsync();
        return rows > 0;
    }
}
