using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Traffic.Core.Clients;

public class SchemaRegistryClient : ISchemaRegistryClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<SchemaRegistryClient> _logger;

    private static DateTime _lastUnreachableAt = DateTime.MinValue;
    private static readonly TimeSpan CooldownPeriod = TimeSpan.FromSeconds(15);
    private static readonly int[] RetryDelaysMs = [2000, 4000, 8000];

    public SchemaRegistryClient(HttpClient httpClient, ILogger<SchemaRegistryClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<SchemaCompatibilityResult> IsSchemaCompatibleAsync(string schemaName, int version, CancellationToken ct = default)
    {
        // Cooldown: if we already confirmed the registry was unreachable within 15s,
        // skip the 3-attempt retry sequence and fail fast.
        if (DateTime.UtcNow - _lastUnreachableAt < CooldownPeriod)
            return SchemaCompatibilityResult.Unreachable;

        for (int attempt = 0; attempt <= 2; attempt++)
        {
            try
            {
                var response = await _httpClient.GetAsync(
                    $"/api/v1/schemas/{schemaName}/versions/{version}/compatibility", ct);

                if (!response.IsSuccessStatusCode)
                {
                    // 5xx means the registry itself is broken — treat as unreachable.
                    // 4xx means the schema genuinely isn't compatible.
                    return (int)response.StatusCode >= 500
                        ? SchemaCompatibilityResult.Unreachable
                        : SchemaCompatibilityResult.Incompatible;
                }

                var result = await response.Content.ReadFromJsonAsync<CompatibilityResult>(cancellationToken: ct);
                if (result?.Compatible == true)
                {
                    _lastUnreachableAt = DateTime.MinValue;
                    return SchemaCompatibilityResult.Compatible;
                }

                return SchemaCompatibilityResult.Incompatible;
            }
            catch (HttpRequestException)
            {
                _logger.LogWarning("Schema Registry unreachable for {Schema} v{Version} (attempt {Attempt}/3)", schemaName, version, attempt + 1);
            }
            catch (TaskCanceledException)
            {
                _logger.LogWarning("Schema Registry timeout for {Schema} v{Version} (attempt {Attempt}/3)", schemaName, version, attempt + 1);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Schema Registry error for {Schema} v{Version} (attempt {Attempt}/3)", schemaName, version, attempt + 1);
            }

            if (attempt < 2)
            {
                await Task.Delay(RetryDelaysMs[attempt], ct);
            }
        }

        _lastUnreachableAt = DateTime.UtcNow;
        return SchemaCompatibilityResult.Unreachable;
    }

    private record CompatibilityResult(string Name, int Version, bool Compatible);
}
