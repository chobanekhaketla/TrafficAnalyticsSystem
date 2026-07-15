using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Traffic.Core.Clients;
using Traffic.Core.Interfaces;
using Traffic.Core.Messages;

namespace Traffic.Ingestion.Proxy.Services
{
    public class OutboxRelayService : BackgroundService
    {
        private readonly NpgsqlDataSource _dataSource;
        private readonly ITelemetryPublisher _publisher;
        private readonly ISchemaRegistryClient _schemaRegistry;
        private readonly ILogger<OutboxRelayService> _logger;

        private const int BaseDelayMs = 2000;
        private const int MaxDelayMs = 60000;

        // A row that fails this many times in a row (bad JSON, permanently broken
        // envelope, etc.) is never going to succeed by retrying it again — stop
        // polling it instead of hammering it forever every ~2s.
        private const int MaxRetryCount = 5;

        public OutboxRelayService(NpgsqlDataSource dataSource, ITelemetryPublisher publisher, ISchemaRegistryClient schemaRegistry, ILogger<OutboxRelayService> logger)
        {
            _dataSource = dataSource;
            _publisher = publisher;
            _schemaRegistry = schemaRegistry;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Outbox Relay started. Polling for unprocessed messages.");

            int delayMs = BaseDelayMs;

            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    bool success = false;
                    try
                    {
                        await ProcessBatchAsync(stoppingToken);
                        success = true;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Outbox Relay error: {Message}", ex.Message);
                    }

                    if (success)
                    {
                        delayMs = BaseDelayMs;
                    }
                    else
                    {
                        delayMs = Math.Min(delayMs * 2, MaxDelayMs);
                        _logger.LogWarning("Outbox Relay backing off for {DelayMs}ms", delayMs);
                    }

                    if (!stoppingToken.IsCancellationRequested)
                    {
                        await Task.Delay(delayMs, CancellationToken.None);
                    }
                }
            }
            finally
            {
                _logger.LogInformation("Outbox Relay stopped. In-flight batch completed.");
            }
        }

        private async Task ProcessBatchAsync(CancellationToken ct)
        {
            await using var fetchCmd = _dataSource.CreateCommand(@"
                SELECT id, envelope_json, defer_count, defer_reason, retry_count
                FROM outbox_messages
                WHERE processed_at IS NULL
                  AND retry_count < @maxRetryCount
                  AND (
                    defer_reason IS NULL
                    OR deferred_at IS NULL
                    OR (defer_reason = 'unreachable'  AND deferred_at < NOW() - INTERVAL '15 seconds')
                    OR (defer_reason = 'incompatible' AND deferred_at < NOW() - INTERVAL '5 minutes')
                  )
                ORDER BY created_at ASC
                LIMIT 10");
            fetchCmd.Parameters.AddWithValue("@maxRetryCount", MaxRetryCount);

            var rows = new List<(Guid Id, string Json, int DeferCount, string? DeferReason, int RetryCount)>();

            await using (var reader = await fetchCmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    rows.Add((
                        reader.GetGuid(0),
                        reader.GetString(1),
                        reader.GetInt32(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.GetInt32(4)));
                }
            }

            foreach (var (id, json, deferCount, deferReason, retryCount) in rows)
            {
                if (ct.IsCancellationRequested) break;

                try
                {
                    var envelope = JsonSerializer.Deserialize<EventEnvelope>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (envelope != null)
                    {
                        var result = await _schemaRegistry.IsSchemaCompatibleAsync(envelope.EventType, envelope.SchemaVersion, ct);

                        if (result == SchemaCompatibilityResult.Unreachable)
                        {
                            await using var deferCmd = _dataSource.CreateCommand(@"
                                UPDATE outbox_messages
                                SET defer_count = defer_count + 1, deferred_at = NOW(), defer_reason = 'unreachable'
                                WHERE id = @id");
                            deferCmd.Parameters.AddWithValue("@id", id);
                            await deferCmd.ExecuteNonQueryAsync(ct);
                            continue;
                        }

                        if (result == SchemaCompatibilityResult.Incompatible)
                        {
                            if (deferReason != "incompatible")
                                _logger.LogWarning(
                                    "Schema {EventType} v{Version} not compatible for message {Id} — deferring for 5 min cooldown",
                                    envelope.EventType, envelope.SchemaVersion, id);

                            await using var deferCmd = _dataSource.CreateCommand(@"
                                UPDATE outbox_messages
                                SET defer_count = defer_count + 1, deferred_at = NOW(), defer_reason = 'incompatible'
                                WHERE id = @id");
                            deferCmd.Parameters.AddWithValue("@id", id);
                            await deferCmd.ExecuteNonQueryAsync(ct);
                            continue;
                        }

                        await _publisher.PublishAsync(envelope);
                    }

                    await using var updateCmd = _dataSource.CreateCommand(
                        "UPDATE outbox_messages SET processed_at = NOW() WHERE id = @id");
                    updateCmd.Parameters.AddWithValue("@id", id);
                    await updateCmd.ExecuteNonQueryAsync(ct);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to relay message {Id}: {Message}", id, ex.Message);

                    try
                    {
                        await using var errorCmd = _dataSource.CreateCommand(@"
                            UPDATE outbox_messages SET retry_count = retry_count + 1, last_error = @error WHERE id = @id");
                        errorCmd.Parameters.AddWithValue("@id", id);
                        errorCmd.Parameters.AddWithValue("@error", ex.Message);
                        await errorCmd.ExecuteNonQueryAsync(ct);

                        if (retryCount + 1 >= MaxRetryCount)
                        {
                            _logger.LogError(
                                "Outbox message {Id} failed {RetryCount} times, giving up — it will no longer be retried",
                                id, retryCount + 1);
                        }
                    }
                    catch (Exception innerEx)
                    {
                        _logger.LogError(innerEx, "Failed to update error status for message {Id}", id);
                    }
                }
            }
        }
    }
}
