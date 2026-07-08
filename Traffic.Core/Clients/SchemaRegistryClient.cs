using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Traffic.Core.Clients;

public class SchemaRegistryClient : ISchemaRegistryClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<SchemaRegistryClient> _logger;

    public SchemaRegistryClient(HttpClient httpClient, ILogger<SchemaRegistryClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<SchemaCompatibilityResult> IsSchemaCompatibleAsync(string schemaName, int version, CancellationToken ct = default)
    {
        try
        {
            var response = await _httpClient.GetAsync(
                $"/api/v1/schemas/{schemaName}/versions/{version}/compatibility", ct);

            if (!response.IsSuccessStatusCode)
                return SchemaCompatibilityResult.Incompatible;

            var result = await response.Content.ReadFromJsonAsync<CompatibilityResult>(cancellationToken: ct);
            return result?.Compatible == true
                ? SchemaCompatibilityResult.Compatible
                : SchemaCompatibilityResult.Incompatible;
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("Schema Registry unreachable for {Schema} v{Version}", schemaName, version);
            return SchemaCompatibilityResult.Unreachable;
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning("Schema Registry timeout for {Schema} v{Version}", schemaName, version);
            return SchemaCompatibilityResult.Unreachable;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Schema Registry error for {Schema} v{Version}", schemaName, version);
            return SchemaCompatibilityResult.Unreachable;
        }
    }

    private record CompatibilityResult(string Name, int Version, bool Compatible);
}
