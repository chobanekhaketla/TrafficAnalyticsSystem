namespace Traffic.Core.Clients;

public interface ISchemaRegistryClient
{
    Task<SchemaCompatibilityResult> IsSchemaCompatibleAsync(string schemaName, int version, CancellationToken ct = default);
}
