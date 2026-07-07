namespace Traffic.Core.Clients;

public interface ISchemaRegistryClient
{
    Task<bool> IsSchemaCompatibleAsync(string schemaName, int version, CancellationToken ct = default);
}
