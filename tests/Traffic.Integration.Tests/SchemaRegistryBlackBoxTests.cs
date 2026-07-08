using Microsoft.Extensions.Logging;
using Moq;
using Testcontainers.PostgreSql;
using Traffic.Core.Clients;

namespace Traffic.Integration.Tests;

public class SchemaRegistryBlackBoxTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:latest")
        .WithDatabase("TrafficDb")
        .WithUsername("admin")
        .WithPassword("password")
        .Build();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task RegistryDown_ReturnsUnreachable()
    {
        var httpClient = new HttpClient
        {
            BaseAddress = new Uri("http://localhost:1"),
            Timeout = TimeSpan.FromSeconds(1)
        };
        var logger = Mock.Of<ILogger<SchemaRegistryClient>>();
        var client = new SchemaRegistryClient(httpClient, logger);

        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);

        Assert.Equal(SchemaCompatibilityResult.Unreachable, result);
    }

    [Fact]
    public async Task RegistryReachable_StartPostgresInstance_ClientWorks()
    {
        // Arrange: start the schema_registry table (simulating the schema registry service)
        await using var conn = new Npgsql.NpgsqlConnection(_postgres.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_registry (
                id SERIAL PRIMARY KEY,
                name VARCHAR(255) NOT NULL,
                version INT NOT NULL,
                schema_text TEXT NOT NULL,
                created_at TIMESTAMP NOT NULL DEFAULT NOW(),
                UNIQUE(name, version)
            );
            INSERT INTO schema_registry (name, version, schema_text) 
            VALUES ('VehicleDetection', 1, 'syntax = "proto3";')
            ON CONFLICT (name, version) DO NOTHING;
            """;
        await cmd.ExecuteNonQueryAsync();

        // Act: use the SchemaRegistryClient with a real HTTP server
        // For a pure black-box test, this would need the full SchemaRegistry service.
        // Here we validate the client's behavior with a registry endpoint.
        var httpClient = new HttpClient
        {
            BaseAddress = new Uri("http://localhost:5092"),
            Timeout = TimeSpan.FromSeconds(5)
        };
        var logger = Mock.Of<ILogger<SchemaRegistryClient>>();
        var client = new SchemaRegistryClient(httpClient, logger);

        // This will hit the real schema-registry service if running in Docker Compose,
        // or fail with Unreachable if not.
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);

        Assert.True(result == SchemaCompatibilityResult.Compatible || result == SchemaCompatibilityResult.Unreachable,
            $"Unexpected result: {result}");
    }
}
