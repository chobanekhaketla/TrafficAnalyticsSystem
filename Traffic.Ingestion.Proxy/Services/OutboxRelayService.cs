using System;
using System.Collections.Concurrent;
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
        private static readonly TimeSpan SchemaCooldownPeriod = TimeSpan.FromSeconds(15);
        private readonly ConcurrentDictionary<Guid, DateTime> _schemaCooldowns = new();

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
                SELECT id, envelope_json FROM outbox_messages
                WHERE processed_at IS NULL
                ORDER BY created_at ASC
                LIMIT 10");

            var rows = new List<(Guid Id, string Json)>();

            await using (var reader = await fetchCmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    rows.Add((reader.GetGuid(0), reader.GetString(1)));
                }
            }

            foreach (var (id, json) in rows)
            {
                if (ct.IsCancellationRequested) break;

                // Skip rows in schema-registry cooldown to avoid retry storms
                if (_schemaCooldowns.TryGetValue(id, out var cooldownUntil) && cooldownUntil > DateTime.UtcNow)
                    continue;

                try
                {
                    var envelope = JsonSerializer.Deserialize<EventEnvelope>(json);
                    if (envelope != null)
                    {
                        var result = await _schemaRegistry.IsSchemaCompatibleAsync(envelope.EventType, envelope.SchemaVersion, ct);

                        if (result == SchemaCompatibilityResult.Unreachable)
                        {
                            _logger.LogWarning("Schema Registry unreachable, deferring message {Id} for 15s", id);
                            _schemaCooldowns[id] = DateTime.UtcNow.Add(SchemaCooldownPeriod);
                            SweepCooldowns();
                            continue;
                        }

                        if (result == SchemaCompatibilityResult.Incompatible)
                        {
                            _logger.LogWarning("Schema {EventType} v{Version} not compatible, skipping publish for {Id}", envelope.EventType, envelope.SchemaVersion, id);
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
                    }
                    catch (Exception innerEx)
                    {
                        _logger.LogError(innerEx, "Failed to update error status for message {Id}", id);
                    }
                }
            }
        }
        private void SweepCooldowns()
        {
            if (_schemaCooldowns.Count > 100)
            {
                var cutoff = DateTime.UtcNow.AddSeconds(-60);
                foreach (var kvp in _schemaCooldowns)
                {
                    if (kvp.Value < cutoff)
                        _schemaCooldowns.TryRemove(kvp.Key, out _);
                }
            }
        }
    }
}
