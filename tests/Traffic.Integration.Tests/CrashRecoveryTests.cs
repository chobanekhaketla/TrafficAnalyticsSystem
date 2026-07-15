// Verifies: crash recovery via DB-state seeding — transactional outbox relaying works correctly
using Microsoft.Extensions.Logging;
using Moq;
using Npgsql;
using Traffic.Core.Clients;
using Traffic.Core.Interfaces;
using Traffic.Core.Messages;
using Traffic.Database.Migrations;
using Traffic.Ingestion.Proxy.Services;
using Traffic.Integration.Tests.Helpers;
using Testcontainers.PostgreSql;

namespace Traffic.Integration.Tests;

public class CrashRecoveryTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:latest")
        .WithDatabase("TrafficDb")
        .WithUsername("admin")
        .WithPassword("password")
        .Build();

    private NpgsqlDataSource _dataSource = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _dataSource = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        DbUpRunner.Run(_postgres.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        _dataSource.Dispose();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task NeverPickedUpRows_AllProcessed()
    {
        // Verifies: crash recovery picks up "never picked up" rows and publishes each exactly once
        var suffix = Guid.NewGuid().ToString("N");
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var idempotencyKey = $"cr-recovery-{suffix}";

        foreach (var id in ids)
            await InsertOutboxRowAsync(id, idempotencyKey);

        var schemaRegistry = new Mock<ISchemaRegistryClient>(MockBehavior.Strict);
        schemaRegistry.Setup(r => r.IsSchemaCompatibleAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SchemaCompatibilityResult.Compatible);

        var publisher = new Mock<ITelemetryPublisher>(MockBehavior.Strict);
        var published = new List<EventEnvelope>();
        publisher.Setup(p => p.PublishAsync(It.IsAny<EventEnvelope>()))
            .Callback<EventEnvelope>(e => published.Add(e))
            .Returns(Task.CompletedTask);

        var logger = Mock.Of<ILogger<OutboxRelayService>>();
        var service = new OutboxRelayService(_dataSource, publisher.Object, schemaRegistry.Object, logger);

        var batchMethod = typeof(OutboxRelayService).GetMethod("ProcessBatchAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(batchMethod);

        await (Task)batchMethod.Invoke(service, [CancellationToken.None])!;

        await AsyncAssert.WaitAsync(async () =>
        {
            await using var conn = await _dataSource.OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM outbox_messages WHERE id = ANY(@ids) AND processed_at IS NOT NULL";
            cmd.Parameters.AddWithValue("@ids", ids);
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return count == 3;
        }, "Expected all 3 rows to be marked as processed");

        Assert.Equal(3, published.Count);
    }

    [Fact]
    public async Task AlreadyProcessedRows_Skipped()
    {
        // Verifies: crash recovery skips rows already marked as processed
        var suffix = Guid.NewGuid().ToString("N");
        var unprocessedId = Guid.NewGuid();
        var processedId = Guid.NewGuid();
        var idempotencyKey = $"cr-skip-{suffix}";

        await InsertOutboxRowAsync(unprocessedId, idempotencyKey);
        await InsertProcessedRowAsync(processedId, idempotencyKey);

        var schemaRegistry = new Mock<ISchemaRegistryClient>(MockBehavior.Strict);
        schemaRegistry.Setup(r => r.IsSchemaCompatibleAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SchemaCompatibilityResult.Compatible);

        var publisher = new Mock<ITelemetryPublisher>(MockBehavior.Strict);
        var published = new List<EventEnvelope>();
        publisher.Setup(p => p.PublishAsync(It.IsAny<EventEnvelope>()))
            .Callback<EventEnvelope>(e => published.Add(e))
            .Returns(Task.CompletedTask);

        var logger = Mock.Of<ILogger<OutboxRelayService>>();
        var service = new OutboxRelayService(_dataSource, publisher.Object, schemaRegistry.Object, logger);

        var batchMethod = typeof(OutboxRelayService).GetMethod("ProcessBatchAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(batchMethod);

        await (Task)batchMethod.Invoke(service, [CancellationToken.None])!;

        await AsyncAssert.WaitAsync(async () =>
        {
            await using var conn = await _dataSource.OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT processed_at IS NOT NULL FROM outbox_messages WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", unprocessedId);
            var result = await cmd.ExecuteScalarAsync();
            return result is bool b && b;
        }, "Unprocessed row was not marked as processed");

        await using (var conn = await _dataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT processed_at FROM outbox_messages WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", processedId);
            var result = await cmd.ExecuteScalarAsync();
            Assert.IsNotType<DBNull>(result);
        }

        Assert.Single(published);
    }

    [Fact]
    public async Task NoDuplicateProcessing_AcrossCombinedScenarios()
    {
        // Verifies: combined never-picked-up + already-processed rows result in correct state with no duplicates
        var suffix = Guid.NewGuid().ToString("N");
        var neverPickedIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var processedId = Guid.NewGuid();
        var idempotencyKey = $"cr-nodup-{suffix}";

        foreach (var id in neverPickedIds)
            await InsertOutboxRowAsync(id, idempotencyKey);
        await InsertProcessedRowAsync(processedId, idempotencyKey);

        var schemaRegistry = new Mock<ISchemaRegistryClient>(MockBehavior.Strict);
        schemaRegistry.Setup(r => r.IsSchemaCompatibleAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SchemaCompatibilityResult.Compatible);

        var publisher = new Mock<ITelemetryPublisher>(MockBehavior.Strict);
        var published = new List<EventEnvelope>();
        publisher.Setup(p => p.PublishAsync(It.IsAny<EventEnvelope>()))
            .Callback<EventEnvelope>(e => published.Add(e))
            .Returns(Task.CompletedTask);

        var logger = Mock.Of<ILogger<OutboxRelayService>>();
        var service = new OutboxRelayService(_dataSource, publisher.Object, schemaRegistry.Object, logger);

        var batchMethod = typeof(OutboxRelayService).GetMethod("ProcessBatchAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(batchMethod);

        await (Task)batchMethod.Invoke(service, [CancellationToken.None])!;

        await AsyncAssert.WaitAsync(async () =>
        {
            await using var conn = await _dataSource.OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM outbox_messages WHERE id = ANY(@ids) AND processed_at IS NOT NULL";
            cmd.Parameters.AddWithValue("@ids", neverPickedIds);
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return count == 2;
        }, "Expected both unprocessed rows to be marked as processed");

        await using (var conn = await _dataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT processed_at FROM outbox_messages WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", processedId);
            var result = await cmd.ExecuteScalarAsync();
            Assert.IsNotType<DBNull>(result);
        }

        Assert.Equal(2, published.Count);

        await using (var conn = await _dataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM outbox_messages";
            var totalCount = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            Assert.Equal(3, totalCount);
        }
    }

    private async Task InsertOutboxRowAsync(Guid id, string idempotencyKey)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO outbox_messages (id, envelope_json, created_at, retry_count, last_error, defer_count, deferred_at, defer_reason)
            VALUES (@id, @json, NOW(), 0, NULL, 0, NULL, NULL)
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@json", $$"""
            {"eventType":"VehicleDetected.v1","eventId":"{{id:N}}","idempotencyKey":"{{idempotencyKey}}","producerId":"cr-test","correlationId":"{{id:N}}","occurredAt":"2024-01-01T00:00:00Z","payload":"AQID","schemaVersion":1,"contentType":"application/x-protobuf"}
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task InsertProcessedRowAsync(Guid id, string idempotencyKey)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO outbox_messages (id, envelope_json, created_at, processed_at, retry_count, last_error, defer_count, deferred_at, defer_reason)
            VALUES (@id, @json, NOW(), NOW() - INTERVAL '1 hour', 0, NULL, 0, NULL, NULL)
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@json", $$"""
            {"eventType":"VehicleDetected.v1","eventId":"{{id:N}}","idempotencyKey":"{{idempotencyKey}}","producerId":"cr-test","correlationId":"{{id:N}}","occurredAt":"2024-01-01T00:00:00Z","payload":"AQID","schemaVersion":1,"contentType":"application/x-protobuf"}
            """);
        await cmd.ExecuteNonQueryAsync();
    }
}
