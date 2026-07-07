using System.Text.Json;
using System.Threading.Tasks;
using Npgsql;
using Traffic.Core.Messages;

namespace Traffic.Ingestion.Proxy.Services
{
    public class OutboxWriter
    {
        private readonly NpgsqlDataSource _dataSource;

        public OutboxWriter(NpgsqlDataSource dataSource)
        {
            _dataSource = dataSource;
        }

        public async Task WriteAsync(EventEnvelope envelope)
        {
            await using var conn = await _dataSource.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO outbox_messages (id, envelope_json)
                VALUES (@id, @json)";
            cmd.Transaction = tx;

            cmd.Parameters.AddWithValue("@id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(envelope));

            await cmd.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
    }
}
