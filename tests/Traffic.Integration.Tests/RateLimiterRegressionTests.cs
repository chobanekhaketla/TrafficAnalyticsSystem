using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Testcontainers.PostgreSql;
using Traffic.Ingestion.Proxy;

namespace Traffic.Integration.Tests;

public class RateLimiterRegressionTests : IAsyncLifetime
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
    public async Task AuthenticatedOverflow_IsWrittenToOutbox()
    {
        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((context, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Database:ConnectionString"] = _connectionString,
                        ["Auth:ApiKey"] = "test-api-key",
                        ["SchemaRegistry:BaseUrl"] = "http://localhost:1",
                        ["RabbitMQ:Host"] = "localhost",
                    });
                });
            });

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "test-api-key");

        const int totalRequests = 110;

        HttpContent MakeContent(int i)
        {
            var body = JsonSerializer.Serialize(new
            {
                eventType = "VehicleDetected.v1",
                eventId = $"r3-evt-{i:D4}",
                idempotencyKey = $"r3-key-{i:D4}",
                producerId = "r3-test",
                correlationId = $"r3-corr-{i:D4}",
                occurredAt = DateTime.UtcNow,
                payload = Convert.ToBase64String([10, 20, 30]),
                schemaVersion = 1,
                contentType = "application/x-protobuf"
            });
            return new StringContent(body, Encoding.UTF8, "application/json");
        }

        var tasks = Enumerable.Range(0, totalRequests)
            .Select(i => client.PostAsync("/api/v1/telemetry", MakeContent(i)));
        var results = await Task.WhenAll(tasks);

        var accepted = results.Count(r => r.StatusCode == System.Net.HttpStatusCode.Accepted);
        var rejected = results.Count(r => r.StatusCode == System.Net.HttpStatusCode.TooManyRequests);

        Assert.True(rejected > 0, $"Expected at least one 429, got {rejected} 429 and {accepted} 202");

        var rejectedBody = await results.First(r => r.StatusCode == System.Net.HttpStatusCode.TooManyRequests).Content.ReadAsStringAsync();
        var rejectedJson = JsonSerializer.Deserialize<JsonElement>(rejectedBody);
        Assert.True(rejectedJson.TryGetProperty("accepted", out var acceptedValue) && acceptedValue.GetBoolean(),
            "429 response should contain accepted: true");

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var countCmd = conn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM outbox_messages";
        var rowCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync());

        Assert.True(rowCount > totalRequests - 10,
            $"Expected most requests to be in outbox ({rowCount} rows, expected > {totalRequests - 10})");

        factory.Dispose();
    }
}
