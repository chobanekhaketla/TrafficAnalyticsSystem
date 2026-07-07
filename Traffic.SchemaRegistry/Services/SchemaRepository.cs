using Npgsql;
using Traffic.SchemaRegistry.Models;

namespace Traffic.SchemaRegistry.Services;

public class SchemaRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public SchemaRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<bool> TryRegisterAsync(string name, int version, string schemaText)
    {
        const string sql = @"
            INSERT INTO schema_registry (name, version, schema_text)
            VALUES (@name, @version, @schemaText)
            ON CONFLICT (name, version) DO NOTHING";

        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@version", version);
        cmd.Parameters.AddWithValue("@schemaText", schemaText);

        int rows = await cmd.ExecuteNonQueryAsync();
        return rows > 0;
    }

    public async Task<bool> IsRegisteredAsync(string name, int version)
    {
        const string sql = @"
            SELECT COUNT(1) FROM schema_registry
            WHERE name = @name AND version = @version";

        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@version", version);

        long count = (long)(await cmd.ExecuteScalarAsync())!;
        return count > 0;
    }

    public async Task<List<SchemaEntry>> ListVersionsAsync(string name)
    {
        const string sql = @"
            SELECT version, schema_text, created_at
            FROM schema_registry
            WHERE name = @name
            ORDER BY version DESC";

        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("@name", name);

        var results = new List<SchemaEntry>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(new SchemaEntry
            {
                Version = reader.GetInt32(0),
                SchemaText = reader.GetString(1),
                CreatedAt = reader.GetDateTime(2)
            });
        }
        return results;
    }
}
