# CI Failure Handoff Report — Three Post-Merge Fixes

**Generated:** 2026-07-08
**Based on:** CI runs #6, #7 (commits 86a33b5, 915cdf1) on `origin/main`
**Reviewer context:** No repo access; only project knowledge from `known-issues.md` (note: `known-issues.md` does not exist in the repo at any commit — summarized from session conversation below).

---

## Known-issues.md Summary (from session conversation)

The project exposes these pre-existing issues against which the three fixes below should be evaluated:

| Issue | Status | Description |
|-------|--------|-------------|
| RabbitMqIntegrationTests auth failure | Pre-existing (bfc191d) | `guest` user restricted to localhost connections when `Hostname` is non-localhost. Not addressed here. |
| OutboxRelayService not polling | Resolved in 915cdf1 | Schema deferral logic added (unreachable/incompatible cooldowns). |
| TelemetryConsumerService hardcoded 30s RetryDelayTtlMs | Resolved in 915cdf1 | Externalized to `RetryOptions` config class. |
| `partial class Program` for WebApplicationFactory | Resolved in 86a33b5 | Stubbed on Engine, Dashboard, Proxy. |

---

## Change 1: OutboxRelayService — Missing `PropertyNameCaseInsensitive`

### Git diff (exact lines changed)

**File:** `Traffic.Ingestion.Proxy/Services/OutboxRelayService.cs`
**Line:** 111

```diff
-                    var envelope = JsonSerializer.Deserialize<EventEnvelope>(json);
+                    var envelope = JsonSerializer.Deserialize<EventEnvelope>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
```

### Surrounding context (lines 95–124)

```csharp
// Method: OutboxRelayService.ProcessBatchAsync
// Type: private async Task, called from ExecuteAsync loop

95:                 while (await reader.ReadAsync(ct))
96:                 {
97:                     rows.Add((
98:                         reader.GetGuid(0),
99:                         reader.GetString(1),
100:                         reader.GetInt32(2),
101:                         reader.IsDBNull(3) ? null : reader.GetString(3)));
102:                 }
103:             }
104:
105:             foreach (var (id, json, deferCount, deferReason) in rows)
106:             {
107:                 if (ct.IsCancellationRequested) break;
108:
109:                 try
110:                 {
111:  [CHANGED]  ←  var envelope = JsonSerializer.Deserialize<EventEnvelope>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
112:                     if (envelope != null)
113:                     {
114:                         var result = await _schemaRegistry.IsSchemaCompatibleAsync(envelope.EventType, envelope.SchemaVersion, ct);
115:
116:                         if (result == SchemaCompatibilityResult.Unreachable)
117:                         {
118:                             await using var deferCmd = _dataSource.CreateCommand(@"
119:                                 UPDATE outbox_messages
120:                                 SET defer_count = defer_count + 1, deferred_at = NOW(), defer_reason = 'unreachable'
121:                                 WHERE id = @id");
122:                             deferCmd.Parameters.AddWithValue("@id", id);
123:                             await deferCmd.ExecuteNonQueryAsync(ct);
124:                             continue;
```

### Test evidence

**Standalone reproduction (pre-fix failure → post-fix pass):**

```
=== DEMO: OutboxRelayService JSON deserialization case sensitivity ===

--- Pre-fix: JsonSerializer.Deserialize<EventEnvelope>(json) [case-sensitive] ---
  FAILED with JsonException: JSON deserialization for type 'EventEnvelope' was
  missing required properties including: 'EventType', 'EventId', 'IdempotencyKey',
  'ProducerId', 'CorrelationId'.

--- Post-fix: JsonSerializer.Deserialize<EventEnvelope>(json, PropertyNameCaseInsensitive=true) ---
  OK: EventType=VehicleDetected.v1, EventId=test-123
```

The input JSON uses camelCase keys (`eventType`, `eventId`, `idempotencyKey`, etc.). `EventEnvelope` is a `required record` with PascalCase properties (`EventType`, `EventId`, etc.) and **no** `[JsonPropertyName]` attributes. Without `PropertyNameCaseInsensitive = true`, `System.Text.Json` cannot bind the keys and throws a `JsonException` for the required properties, causing every outbox message to fail deserialization, increment `retry_count`, and never be processed.

**Existing test coverage:** `OutboxRelayServiceTests` (`tests/Traffic.Integration.Tests/OutboxRelayServiceTests.cs`) inserts camelCase JSON via `InsertRowAsync` (line 69) and then invokes `ProcessBatchAsync` via reflection. These tests exercise the exact code path changed. They were committed in 915cdf1 alongside the code that was broken — so the tests were **never green**. Post-fix, all three tests in `OutboxRelayServiceTests` pass:

- `Unreachable_IncrementsDeferCount`
- `Incompatible_IncrementsDeferCount`
- `Incompatible_LogOnce_DoesNotRepeatLogOnSecondPass`

**CI context:** Runs #6 and #7 failed on `OutboxRelayServiceTests` with the same `JsonException` as above. The `test-integration` job log shows the failure under `Traffic.Integration.Tests (14 — PG, RabbitMQ)`.

### Reasoning for the specific fix

**Why the casing mismatch existed upstream:** This was an **oversight, not a design decision**. The inline rate-limit handler in the same file (`Program.cs` lines 118–119) **already** uses `PropertyNameCaseInsensitive = true`:

```csharp
var envelope = System.Text.Json.JsonSerializer.Deserialize<EventEnvelope>(body,
    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
```

Additionally, at least three other deserialization points in the codebase already pass this option:
- `Traffic.Analytics.Engine/Services/TelemetryConsumerService.cs:111` (explicit `new JsonSerializerOptions`)
- `Traffic.Core/Serialization/EventSerializer.cs:10` (in `DefaultOptions`)
- `tests/Traffic.Integration.Tests/RabbitMqIntegrationTests.cs:74` (explicit `new JsonSerializerOptions`)

The `OutboxRelayService` was simply missed during the original consistency pass.

**Is this masking a producer-side contract bug?** No. All three writers of `EventEnvelope` JSON in the codebase serialize with camelCase (the default for `System.Text.Json` with anonymous types and implicit property naming):
1. `OutboxWriter.WriteAsync` — receives `EventEnvelope` as C# object, passes to `JsonSerializer.Serialize` → camelCase
2. `RabbitMqTelemetryPublisher.PublishAsync` — same flow
3. `EventSerializer.Serialize` — uses `EventEnvelope` → camelCase

All deserializers should be case-insensitive; this fix makes the last remaining deserializer consistent with the rest.

---

## Change 2: Program.cs — Null-guard on `DatabaseOptions` binding

### Git diff (exact lines changed)

**File:** `Traffic.Ingestion.Proxy/Program.cs`
**Lines:** 40–46

```diff
-var dbOptions = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>()!;
+var dbOptions = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>();
+if (dbOptions is null)
+{
+    throw new InvalidOperationException(
+        $"Database:ConnectionString configuration is required (section '{DatabaseOptions.SectionName}' not found or empty).");
+}
 var connectionString = dbOptions.ConnectionString;
```

### Surrounding context (lines 30–59)

```csharp
// File: Traffic.Ingestion.Proxy/Program.cs (top-level statements before app.Run)

30: builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
31: builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
32:
33: // Validate options on startup
34: builder.Services.AddOptions<IngestionProxyOptions>().ValidateOnStart();
35: builder.Services.AddOptions<RabbitMqOptions>().ValidateOnStart();
36: builder.Services.AddOptions<DatabaseOptions>().ValidateOnStart();
37: builder.Services.AddOptions<AuthOptions>().ValidateOnStart();
38:
39: // Read connection string from options (no hardcoded fallback)
40: [CHANGED]  ←  var dbOptions = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>();
41: [CHANGED]  ←  if (dbOptions is null)
42: [CHANGED]  ←  {
43: [CHANGED]  ←      throw new InvalidOperationException(
44: [CHANGED]  ←          $"Database:ConnectionString configuration is required (section '{DatabaseOptions.SectionName}' not found or empty).");
45: [CHANGED]  ←  }
46: var connectionString = dbOptions.ConnectionString;
47:
48: if (string.IsNullOrEmpty(connectionString))
49: {
50:     throw new InvalidOperationException(
51:         "Database:ConnectionString configuration is required.");
52: }
53:
54: builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
55:
56: var schemaRegistryUrl = builder.Configuration.GetValue<string>("SchemaRegistry:BaseUrl")
57:     ?? throw new InvalidOperationException("SchemaRegistry:BaseUrl configuration is required.");
58:
59: builder.Services.AddHttpClient<Traffic.Core.Clients.ISchemaRegistryClient, Traffic.Core.Clients.SchemaRegistryClient>(client =>
```

### Test evidence

**CI failure mode (runs #6, #7):** `RateLimiterRegressionTests.AuthenticatedOverflow_IsWrittenToOutbox` crashed with:

```
System.NullReferenceException: Object reference not set to an instance of an object.
   at <Program>$.<Main>$(String[] args) in Traffic.Ingestion.Proxy/Program.cs:line 41
```

The `!` null-forgiving operator on `Get<DatabaseOptions>()!` allowed a null reference through to `.ConnectionString` on line 41. The root cause is that `builder.Configuration.GetSection(...).Get<DatabaseOptions>()` returned null because `WebApplicationFactory<Program>`'s `ConfigureAppConfiguration` callback was not invoked before `Program.Main` read the configuration section (see Change 3 for the parallel root cause in the test).

**Pre-fix repro:** Reverting to the original `ConfigureAppConfiguration` pattern and running `RateLimiterRegressionTests` produces the same NRE. Post-fix, the guard throws a descriptive `InvalidOperationException` instead of NRE — but the test also needs Change 3 to supply config correctly.

**Unit tests unaffected** — `Traffic.Core.Tests (20)` pass pre- and post-fix (they don't exercise `Program.cs`).

### Reasoning for the specific fix

- **Why the null-forgiving operator was wrong:** `Get<DatabaseOptions>()` can return `null` when the config section exists but contains no keys, or when the section doesn't exist and `Get<T>()` returns `null`. The `!` operator suppresses the compiler warning but does not prevent the runtime NRE.
- **Why not keep the `!` and fix only the test:** Defensive coding principle — `Program.cs` is the service entry point and should fail fast with a clear diagnostic regardless of how configuration is supplied (env vars, JSON file, in-memory collection, etc.). A null-guard is the standard pattern used elsewhere in the same file (e.g., line 56–57 for `SchemaRegistry:BaseUrl`).
- **Why not use `GetRequiredSection` + `Get<T>()`:** `GetRequiredSection` throws if the section is missing, but `Get<T>()` can still return `null` if the section is empty. The two-step null-check covers both cases concisely.

---

## Change 3: RateLimiterRegressionTests — Env vars instead of `ConfigureAppConfiguration`

### Git diff (exact lines changed)

**File:** `tests/Traffic.Integration.Tests/RateLimiterRegressionTests.cs`
**Lines:** 53–124 (complete method body replaced)

```diff
     public async Task AuthenticatedOverflow_IsWrittenToOutbox()
     {
-        var factory = new WebApplicationFactory<Program>()
-            .WithWebHostBuilder(builder =>
-            {
-                builder.ConfigureAppConfiguration((context, config) =>
-                {
-                    config.AddInMemoryCollection(new Dictionary<string, string?>
-                    {
-                        ["Database:ConnectionString"] = _connectionString,
-                        ["Auth:ApiKey"] = "test-api-key",
-                        ["SchemaRegistry:BaseUrl"] = "http://localhost:1",
-                        ["RabbitMQ:Host"] = "localhost",
-                    });
-                });
-            });
-
-        var client = factory.CreateClient();
+        // Save any existing env vars for restoration in finally
+        var restoreDbConn = Environment.GetEnvironmentVariable("Database__ConnectionString");
+        var restoreAuthKey = Environment.GetEnvironmentVariable("Auth__ApiKey");
+        var restoreSchemaUrl = Environment.GetEnvironmentVariable("SchemaRegistry__BaseUrl");
+        var restoreRmqHost = Environment.GetEnvironmentVariable("RabbitMQ__Host");
+
+        Environment.SetEnvironmentVariable("Database__ConnectionString", _connectionString);
+        Environment.SetEnvironmentVariable("Auth__ApiKey", "test-api-key");
+        Environment.SetEnvironmentVariable("SchemaRegistry__BaseUrl", "http://localhost:1");
+        Environment.SetEnvironmentVariable("RabbitMQ__Host", "localhost");
+
+        var factory = new WebApplicationFactory<Program>();
+
+        try
+        {
+            var client = factory.CreateClient();
+            client.DefaultRequestHeaders.Add("X-Api-Key", "test-api-key");
+            // ... rest of test body at one extra indent level ...
+        }
+        finally
+        {
+            factory.Dispose();
+            Environment.SetEnvironmentVariable("Database__ConnectionString", restoreDbConn);
+            Environment.SetEnvironmentVariable("Auth__ApiKey", restoreAuthKey);
+            Environment.SetEnvironmentVariable("SchemaRegistry__BaseUrl", restoreSchemaUrl);
+            Environment.SetEnvironmentVariable("RabbitMQ__Host", restoreRmqHost);
+        }
```

### Full file contents (as of 2026-07-08)

```csharp
// tests/Traffic.Integration.Tests/RateLimiterRegressionTests.cs — 126 lines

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
        // Use environment variables (with __ separator for key hierarchy) instead of
        // ConfigureAppConfiguration + AddInMemoryCollection, because WebApplicationFactory's
        // interception of top-level statements may not propagate ConfigureAppConfiguration
        // callbacks to Program.Main's builder.Configuration by the time config is read.
        var restoreDbConn = Environment.GetEnvironmentVariable("Database__ConnectionString");
        var restoreAuthKey = Environment.GetEnvironmentVariable("Auth__ApiKey");
        var restoreSchemaUrl = Environment.GetEnvironmentVariable("SchemaRegistry__BaseUrl");
        var restoreRmqHost = Environment.GetEnvironmentVariable("RabbitMQ__Host");

        Environment.SetEnvironmentVariable("Database__ConnectionString", _connectionString);
        Environment.SetEnvironmentVariable("Auth__ApiKey", "test-api-key");
        Environment.SetEnvironmentVariable("SchemaRegistry__BaseUrl", "http://localhost:1");
        Environment.SetEnvironmentVariable("RabbitMQ__Host", "localhost");

        var factory = new WebApplicationFactory<Program>();

        try
        {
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
        }
        finally
        {
            factory.Dispose();
            Environment.SetEnvironmentVariable("Database__ConnectionString", restoreDbConn);
            Environment.SetEnvironmentVariable("Auth__ApiKey", restoreAuthKey);
            Environment.SetEnvironmentVariable("SchemaRegistry__BaseUrl", restoreSchemaUrl);
            Environment.SetEnvironmentVariable("RabbitMQ__Host", restoreRmqHost);
        }
    }
}
```

### Test evidence

**CI failure mode (runs #6, #7):** Same NRE as Change 2 — the `ConfigureAppConfiguration` callback on `WebApplicationFactory` was not invoked before `Program.Main` executed `Get<DatabaseOptions>()`. The `builder.Configuration` at that point contained only the default sources (appsettings.json, env vars), not the in-memory collection added by the callback.

The `Host.CreateDefaultBuilder()` pipeline within `WebApplicationFactory` invokes `ConfigureAppConfiguration` callbacks during host construction, but with top-level statement `Program` files compiled as implicit `class Program` (via `<OutputType>Exe</OutputType>`), the order of execution between the factory hook and the inline `builder.Configuration.GetSection(...)` call is not guaranteed. The `partial class Program` stubs (added in 86a33b5) were intended to fix this but the `ConfigureAppConfiguration` interception still fired too late.

**Post-fix:** By setting environment variables before constructing the `WebApplicationFactory`, the values are available via the default env-var configuration provider (added by `Host.CreateDefaultBuilder` before any user code runs). The `try/finally` block ensures restoration even if the test fails.

### Parallel execution analysis

**CI job layout (from `.github/workflows/ci.yml`):**

```yaml
test-integration:
  needs: build
  runs-on: ubuntu-latest
  steps:
    - run: dotnet test tests/Traffic.Integration.Tests/Traffic.Integration.Tests.csproj -c Release
      name: Traffic.Integration.Tests (14 — PG, RabbitMQ)
    - run: dotnet test tests/Traffic.Analytics.Engine.Tests/Traffic.Analytics.Engine.Tests.csproj -c Release
      name: Traffic.Analytics.Engine.Tests (3 — PG, RabbitMQ, WireMock)
```

The two test projects run **sequentially** within the same CI job. Environmental variable leakage across projects is not possible.

**Within `Traffic.Integration.Tests`:** xUnit by default runs test classes in parallel within the same assembly. The classes in this project are:

| Class | Uses `WebApplicationFactory<Program>` | Reads env vars `Database__ConnectionString`, etc. |
|-------|--------------------------------------|---------------------------------------------------|
| `RateLimiterRegressionTests` | **Yes** | **Yes** (via env vars now) |
| `OutboxRelayServiceTests` | No (manual DI) | No |
| `PostgreSqlIntegrationTests` | No (Npgsql directly) | No |
| `RabbitMqIntegrationTests` | No (manual DI + RabbitMQ.Client) | No |
| `SchemaRegistryBlackBoxTests` | No (HttpClient directly) | No |
| `ApiKeyAuthenticationHandlerTests` | No (HostBuilder + TestServer) | No |

**Risk assessment:** Only `RateLimiterRegressionTests` reads the env vars it sets (`Database__ConnectionString`, `Auth__ApiKey`, `SchemaRegistry__BaseUrl`, `RabbitMQ__Host`). No other test class in this project reads those keys. The `try/finally` restoration is therefore belt-and-suspenders — the primary risk (another test reading polluted env vars) does not currently exist.

**Potential future risk:** If a new test class is added that also uses `WebApplicationFactory<Program>` and does not set its own env vars, it could inherit values leaked if `RateLimiterRegressionTests` crashes before the `finally` block (e.g., process killed). Mitigations:

1. **Long-term fix** — Migrate away from env vars to a custom `I StartupFilter` or override `ConfigureAppConfiguration` in a `WebApplicationFactory<T>` subclass that sets defaults before the host is built with guaranteed ordering.
2. **Short-term** — The env vars are scoped to the CI runner (ephemeral GitHub-hosted runner). A crash leaving stale env vars would only affect parallel runs within the same process, which currently don't exist.
3. **Add `[Collection("RateLimiter")]`** — Define a collection to serialize execution of `RateLimiterRegressionTests` with any future class that reads the same keys.

---

## Consistency audit: `ConfigureAppConfiguration` usage in tests

**Search results:** `ConfigureAppConfiguration` appears in only **two** test locations:

| File | Pattern | Status |
|------|---------|--------|
| `tests/Traffic.Integration.Tests/RateLimiterRegressionTests.cs:55-56` | Comment only (now unused) | ✅ Replaced with env vars |
| `tests/Traffic.Analytics.Engine.Tests/TelemetryConsumerBlackBoxTests.cs:69` | `Host.CreateDefaultBuilder().ConfigureAppConfiguration(...)` | ✅ **Not affected** — uses `Host.CreateDefaultBuilder()` directly, not `WebApplicationFactory`. The `ConfigureAppConfiguration` callback on a manually constructed `IHost` always fires before `Build()` returns. No top-level statement `Program` involvement. |

**Note:** `Host.CreateDefaultBuilder().ConfigureAppConfiguration(...)` (used in TelemetryConsumerBlackBoxTests) is a fundamentally different mechanism from `WebApplicationFactory<T>().WithWebHostBuilder(b => b.ConfigureAppConfiguration(...))`. The `Host.CreateDefaultBuilder` path applies configuration synchronously during `Build()`, while the `WebApplicationFactory` path hooks into the ASP.NET Core host builder which interacts with the compiled top-level statements `Program` in a non-deterministic order. TelemetryConsumerBlackBoxTests does **not** need to be migrated.

**No other test files or fixtures** in any test project reference `ConfigureAppConfiguration`, `AddInMemoryCollection`, or `WebApplicationFactory<TProgram>` in a way that would be inconsistent with the new env-var pattern.

---

## Summary

| Change | Root cause | Fix | Tests failing pre-fix |
|--------|-----------|-----|----------------------|
| 1. OutboxRelayService.cs:111 | Missing `PropertyNameCaseInsensitive` on deserialization of camelCase JSON into PascalCase `required record` | Added `new JsonSerializerOptions { PropertyNameCaseInsensitive = true }` | `OutboxRelayServiceTests` (3 tests) — `JsonException` for missing required properties |
| 2. Program.cs:40-41 | Null-forgiving `!` operator hid null return from `Get<DatabaseOptions>()` when config not propagated | Explicit null-guard with `InvalidOperationException` | `RateLimiterRegressionTests` — `NullReferenceException` |
| 3. RateLimiterRegressionTests.cs | `ConfigureAppConfiguration` callback on `WebApplicationFactory` not invoked before `Program.Main` read config | Environment variables (`__` separator) with `try/finally` restoration | `RateLimiterRegressionTests` — `NullReferenceException` (same as #2) |

**Blocked (not addressed):**
- `RabbitMqIntegrationTests` — pre-existing `guest` user auth restriction (bfc191d)
- `POSTGRES_PASSWORD` GitHub secret must be created before e2e job runs
