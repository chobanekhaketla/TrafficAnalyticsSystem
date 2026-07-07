using System.Net.Http.Json;

namespace Traffic.Core.Clients;

public class SchemaRegistryClient : ISchemaRegistryClient
{
    private readonly HttpClient _httpClient;

    public SchemaRegistryClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<bool> IsSchemaCompatibleAsync(string schemaName, int version, CancellationToken ct = default)
    {
        try
        {
            var response = await _httpClient.GetAsync(
                $"/api/v1/schemas/{schemaName}/versions/{version}/compatibility", ct);

            if (!response.IsSuccessStatusCode)
                return false;

            var result = await response.Content.ReadFromJsonAsync<CompatibilityResult>(cancellationToken: ct);
            return result?.Compatible == true;
        }
        catch
        {
            return false;
        }
    }

    private record CompatibilityResult(string Name, int Version, bool Compatible);
}
