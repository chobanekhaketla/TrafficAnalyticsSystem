using Microsoft.Extensions.Logging;
using Moq;
using Npgsql;
using Testcontainers.PostgreSql;
using Traffic.Core.Clients;
using Traffic.Core.Interfaces;
using Traffic.Core.Messages;
using Traffic.Ingestion.Proxy.Services;

namespace Traffic.Integration.Tests;

public class OutboxRelayServiceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:latest")
        .WithDatabase("TrafficDb")
        .WithUsername("admin")
        .WithPassword("password")
        .Build();

    private NpgsqlDataSource _dataSource = null!;
    private Mock<ISchemaRegistryClient> _schemaRegistry = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _dataSource = NpgsqlDataSource.Create(_postgres.GetConnectionString());

        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS outbox_messages (
                id UUID PRIMARY KEY,
                envelope_json TEXT NOT NULL,
                created_at TIMESTAMP NOT NULL DEFAULT NOW(),
                processed_at TIMESTAMP NULL,
                retry_count INTEGER NOT NULL DEFAULT 0,
                last_error TEXT NULL,
                defer_count INTEGER NOT NULL DEFAULT 0,
                deferred_at TIMESTAMP NULL,
                defer_reason VARCHAR(20) NULL
            );
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        _dataSource.Dispose();
        await _postgres.DisposeAsync();
    }

    private OutboxRelayService CreateService(ISchemaRegistryClient registry)
    {
        var publisher = new Mock<ITelemetryPublisher>(MockBehavior.Strict);
        var logger = new Mock<ILogger<OutboxRelayService>>();
        return new OutboxRelayService(_dataSource, publisher.Object, registry, logger.Object);
    }

    private async Task InsertRowAsync(Guid id, string? reason, DateTime? deferredAt, int deferCount)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO outbox_messages (id, envelope_json, created_at, defer_count, deferred_at, defer_reason)
            VALUES (@id, @json, NOW(), @count, @deferred, @reason)
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@json", """{"eventType":"VehicleDetected.v1","eventId":"test","idempotencyKey":"test","producerId":"test","correlationId":"test","occurredAt":"2024-01-01T00:00:00Z","payload":"AQID","schemaVersion":1,"contentType":"application/x-protobuf"}""");
        cmd.Parameters.AddWithValue("@count", deferCount);
        cmd.Parameters.AddWithValue("@deferred", (object?)deferredAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task AssertRowAsync(Guid id, Action<NpgsqlDataReader> assert)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT defer_count, deferred_at IS NOT NULL, defer_reason, processed_at IS NOT NULL FROM outbox_messages WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        assert(reader);
    }

    [Fact]
    public async Task Unreachable_IncrementsDeferCount()
    {
        var id = Guid.NewGuid();
        await InsertRowAsync(id, null, null, 0);

        _schemaRegistry = new Mock<ISchemaRegistryClient>(MockBehavior.Strict);
        _schemaRegistry.Setup(r => r.IsSchemaCompatibleAsync("VehicleDetected.v1", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SchemaCompatibilityResult.Unreachable);

        var service = CreateService(_schemaRegistry.Object);
        var batchMethod = typeof(OutboxRelayService).GetMethod("ProcessBatchAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(batchMethod);
        await (Task)batchMethod.Invoke(service, [CancellationToken.None])!;

        await AssertRowAsync(id, r =>
        {
            Assert.Equal(1, r.GetInt32(0));          // defer_count = 1
            Assert.True(r.GetBoolean(1));             // deferred_at IS NOT NULL
            Assert.Equal("unreachable", r.GetString(2)); // defer_reason
            Assert.False(r.GetBoolean(3));            // processed_at IS NULL
        });
    }

    [Fact]
    public async Task Incompatible_IncrementsDeferCount()
    {
        var id = Guid.NewGuid();
        await InsertRowAsync(id, null, null, 0);

        _schemaRegistry = new Mock<ISchemaRegistryClient>(MockBehavior.Strict);
        _schemaRegistry.Setup(r => r.IsSchemaCompatibleAsync("VehicleDetected.v1", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SchemaCompatibilityResult.Incompatible);

        var service = CreateService(_schemaRegistry.Object);
        var batchMethod = typeof(OutboxRelayService).GetMethod("ProcessBatchAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(batchMethod);
        await (Task)batchMethod.Invoke(service, [CancellationToken.None])!;

        await AssertRowAsync(id, r =>
        {
            Assert.Equal(1, r.GetInt32(0));          // defer_count = 1
            Assert.True(r.GetBoolean(1));             // deferred_at IS NOT NULL
            Assert.Equal("incompatible", r.GetString(2)); // defer_reason
            Assert.False(r.GetBoolean(3));            // processed_at IS NULL
        });
    }

    [Fact]
    public async Task Incompatible_LogOnce_DoesNotRepeatLogOnSecondPass()
    {
        var id = Guid.NewGuid();
        await InsertRowAsync(id, "incompatible", DateTime.UtcNow.AddMinutes(-6), 5);

        var logger = new Mock<ILogger<OutboxRelayService>>();
        _schemaRegistry = new Mock<ISchemaRegistryClient>(MockBehavior.Strict);
        _schemaRegistry.Setup(r => r.IsSchemaCompatibleAsync("VehicleDetected.v1", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SchemaCompatibilityResult.Incompatible);

        var publisher = new Mock<ITelemetryPublisher>(MockBehavior.Strict);
        var service = new OutboxRelayService(_dataSource, publisher.Object, _schemaRegistry.Object, logger.Object);

        var batchMethod = typeof(OutboxRelayService).GetMethod("ProcessBatchAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(batchMethod);
        await (Task)batchMethod.Invoke(service, [CancellationToken.None])!;

        logger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("not compatible")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);

        await AssertRowAsync(id, r =>
        {
            Assert.Equal(6, r.GetInt32(0));          // defer_count incremented
        });
    }
}
