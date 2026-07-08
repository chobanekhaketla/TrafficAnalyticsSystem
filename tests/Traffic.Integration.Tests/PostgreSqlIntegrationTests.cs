using Google.Protobuf.WellKnownTypes;
using Npgsql;
using Traffic.Core.Models;
using Testcontainers.PostgreSql;

namespace Traffic.Integration.Tests;

public class PostgreSqlIntegrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:latest")
        .WithDatabase("TrafficDb")
        .WithUsername("admin")
        .WithPassword("password")
        .Build();

    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _connectionString = _postgres.GetConnectionString();

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();

        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS VehicleDetections (
                EventId VARCHAR(255),
                CameraId VARCHAR(255) NOT NULL,
                Timestamp TIMESTAMP NOT NULL,
                VehicleType VARCHAR(50) NOT NULL,
                Confidence DOUBLE PRECISION NOT NULL,
                TripwireId VARCHAR(255),
                BboxX INTEGER,
                BboxY INTEGER,
                BboxWidth INTEGER,
                BboxHeight INTEGER
            );

            CREATE TABLE IF NOT EXISTS poisoned_detections (
                id UUID PRIMARY KEY,
                raw_payload TEXT NOT NULL,
                exception_message TEXT NOT NULL,
                quarantined_at TIMESTAMP NOT NULL
            );

            CREATE TABLE IF NOT EXISTS processed_events (
                idempotency_key VARCHAR(255) PRIMARY KEY,
                event_id VARCHAR(255) NOT NULL,
                event_type VARCHAR(100) NOT NULL,
                producer_id VARCHAR(100) NOT NULL,
                produced_at TIMESTAMP NOT NULL,
                processed_at TIMESTAMP NOT NULL DEFAULT NOW()
            );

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
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task InsertDetection_And_ReadItBack()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var insert = conn.CreateCommand();
        insert.CommandText = """
            INSERT INTO VehicleDetections (EventId, CameraId, Timestamp, VehicleType, Confidence, TripwireId, BboxX, BboxY, BboxWidth, BboxHeight)
            VALUES (@e, @c, @t, @v, @conf, @tw, @bx, @by, @bw, @bh)
            """;
        insert.Parameters.AddWithValue("e", "EVT-INT-001");
        insert.Parameters.AddWithValue("c", "CAM-INT-01");
        insert.Parameters.AddWithValue("t", DateTime.UtcNow);
        insert.Parameters.AddWithValue("v", "car");
        insert.Parameters.AddWithValue("conf", 0.92);
        insert.Parameters.AddWithValue("tw", "Line_Northbound_Entry");
        insert.Parameters.AddWithValue("bx", 100);
        insert.Parameters.AddWithValue("by", 200);
        insert.Parameters.AddWithValue("bw", 150);
        insert.Parameters.AddWithValue("bh", 300);
        await insert.ExecuteNonQueryAsync();

        await using var select = conn.CreateCommand();
        select.CommandText = "SELECT CameraId, VehicleType FROM VehicleDetections WHERE EventId = @e";
        select.Parameters.AddWithValue("e", "EVT-INT-001");
        await using var reader = await select.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("CAM-INT-01", reader.GetString(0));
        Assert.Equal("car", reader.GetString(1));
    }

    [Fact]
    public async Task IdempotencyKey_Duplicate_IsIgnored()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        async Task InsertIdempotency(string key)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO processed_events (idempotency_key, event_id, event_type, producer_id, produced_at)
                VALUES (@k, @e, @t, @p, @ts)
                ON CONFLICT (idempotency_key) DO NOTHING
                """;
            cmd.Parameters.AddWithValue("k", key);
            cmd.Parameters.AddWithValue("e", "evt-1");
            cmd.Parameters.AddWithValue("t", "test");
            cmd.Parameters.AddWithValue("p", "tester");
            cmd.Parameters.AddWithValue("ts", DateTime.UtcNow);
            await cmd.ExecuteNonQueryAsync();
        }

        await InsertIdempotency("dup-key-001");
        await InsertIdempotency("dup-key-001");

        await using var countCmd = conn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM processed_events WHERE idempotency_key = 'dup-key-001'";
        var count = Convert.ToInt32(await countCmd.ExecuteScalarAsync());

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task PoisonedDetection_InsertAndRead()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var id = Guid.NewGuid();
        await using var insert = conn.CreateCommand();
        insert.CommandText = "INSERT INTO poisoned_detections (id, raw_payload, exception_message, quarantined_at) VALUES (@id, @raw, @msg, @ts)";
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("raw", "{\"bad\":\"json\"}");
        insert.Parameters.AddWithValue("msg", "Deserialization error");
        insert.Parameters.AddWithValue("ts", DateTime.UtcNow);
        await insert.ExecuteNonQueryAsync();

        await using var select = conn.CreateCommand();
        select.CommandText = "SELECT raw_payload, exception_message FROM poisoned_detections WHERE id = @id";
        select.Parameters.AddWithValue("id", id);
        await using var reader = await select.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("{\"bad\":\"json\"}", reader.GetString(0));
        Assert.Equal("Deserialization error", reader.GetString(1));
    }
}
