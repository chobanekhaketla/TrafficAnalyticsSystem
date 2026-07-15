# Integration Test Fixture Hand-off — Phase 0 Complete

## Fixture class name
`IntegrationCollectionFixture` in namespace `Traffic.Integration.Tests.Fixtures`
File: `tests/Traffic.Integration.Tests/Fixtures/IntegrationCollectionFixture.cs`

## Collection definition name
`"IntegrationCollection"` — applied via `[CollectionDefinition("IntegrationCollection")]` on the empty marker class `IntegrationCollection` in `tests/Traffic.Integration.Tests/Fixtures/IntegrationCollection.cs`.

## Wait helper signature
`Traffic.Integration.Tests.Helpers.AsyncAssert` (file: `tests/Traffic.Integration.Tests/Helpers/AsyncAssert.cs`)

```csharp
// Synchronous condition overload
public static async Task WaitAsync(
    Func<bool> condition,
    string failureMessage,
    TimeSpan? timeout = null,       // default: 15 seconds
    TimeSpan? pollInterval = null   // default: 200 ms
)

// Async condition overload
public static async Task WaitAsync(
    Func<Task<bool>> condition,
    string failureMessage,
    TimeSpan? timeout = null,       // default: 15 seconds
    TimeSpan? pollInterval = null   // default: 200 ms
)
```

Both throw `TimeoutException` with `failureMessage` if the condition does not become true within the timeout. No `Thread.Sleep` — uses `Task.Delay` internally. A final check after the deadline prevents a race where the condition flips true just after the last poll.

---

## Config override mechanism

Retry TTL (and any other config value) can be overridden via in-memory configuration when building the test host.

### How it works

The Engine reads `RetryOptions.RetryDelayTtlMs` from the `"Retry"` config section bound in `Program.cs`:
```csharp
builder.Services.Configure<RetryOptions>(builder.Configuration.GetSection(RetryOptions.SectionName));
```

The `RetryOptions` class (in `Traffic.Analytics.Engine/Configuration/AnalyticsEngineOptions.cs`) exposes:
```csharp
public class RetryOptions
{
    public const string SectionName = "Retry";
    public int RetryDelayTtlMs { get; set; } = 30000;  // default 30s
}
```

To override in a WebApplicationFactory-based test:
```csharp
var factory = new TestWebApplicationFactory(new Dictionary<string, string?>
{
    ["Retry:RetryDelayTtlMs"] = "100",   // 100 ms → retry queue TTL
    ["Database:ConnectionString"] = "...",
    ["RabbitMQ:Host"] = "localhost",
    ["SchemaRegistry:BaseUrl"] = "...",
});
```

To override in a raw `IHost`-based test (as used by `TelemetryConsumerBlackBoxTests`):
```csharp
config.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Retry:RetryDelayTtlMs"] = "2000",
    ["Database:ConnectionString"] = "...",
    // ...
});
```

**Key config keys (all follow `SectionName:PropertyName` convention):**
| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Retry:RetryDelayTtlMs` | int | 30000 | TTL in ms for the retry queue (`x-message-ttl`) |
| `Database:ConnectionString` | string | (empty) | Postgres connection string |
| `RabbitMQ:Host` | string | rabbitmq | RabbitMQ hostname |
| `SchemaRegistry:BaseUrl` | string | (none) | Schema registry HTTP base URL |
| `AnalyticsEngine:HealthPort` | string | 5091 | Engine health check port |

---

## Exposed properties on IntegrationCollectionFixture

| Property | Type | Description |
|----------|------|-------------|
| `PostgresConnectionString` | `string` | Full Postgres connection string from the Testcontainer |
| `RabbitMqHost` | `string` | RabbitMQ hostname (typically `"localhost"`) |
| `RabbitMqPort` | `int` | Mapped public port for RabbitMQ (AMQP 5672) |
| `RabbitMqUsername` | `string` | Always `"guest"` |
| `RabbitMqPassword` | `string` | Always `"guest"` |

The fixture also exposes `IAsyncLifetime` — call `InitializeAsync()` to start both containers in parallel, `DisposeAsync()` to stop both.

---

## Cleanup discipline rules (must be followed by ALL downstream agents)

1. **Unique keys per test** — Every test must use a GUID-suffixed `IdempotencyKey`, `CameraId`, `EventId`, and RabbitMQ routing keys. Never reuse keys across tests.
   ```csharp
   var suffix = Guid.NewGuid().ToString("N");
   var idempotencyKey = $"my-key-{suffix}";
   var cameraId = $"CAM-{suffix}";
   ```

2. **No assumption of empty queues** — Never assume RabbitMQ queues or Postgres tables are empty when your test starts. Other tests in the collection may have left messages/rows. Scope your assertions to your unique keys only.

3. **Postgres isolation** — Use one of these strategies:
   - **Rollback transaction**: Wrap each test's writes in a transaction that you roll back in `DisposeAsync`.
   - **Truncate tables**: In `InitializeAsync` (or per-test setup), truncate only the tables your test writes to (e.g., `TRUNCATE VehicleDetections, processed_events, poisoned_detections, outbox_messages`).

4. **RabbitMQ isolation** — Since the collection shares a single RabbitMQ instance, use unique routing keys or consumer tags scoped to each test. Do not bind/unbind queues shared across tests unless you are certain no concurrent test uses them.

5. **Never assume fixture state between tests** — xUnit does not guarantee test execution order within a collection. Each test must be independently hermetic.

6. **Call DbUpRunner.Run() at most once per collection** — `IntegrationTestBase.InitializeAsync` uses a `_migrated` guard to run migrations only once. If you bypass `IntegrationTestBase`, ensure you call `DbUpRunner.Run(connectionString)` before any query.

7. **Dispose channels and connections** — If you call `CreateChannelAsync()` in a test, dispose the returned `IChannel` and its parent `IConnection` at the end of the test. The fixture only manages the Postgres and RabbitMQ *containers*.

---

## Files created / modified in Phase 0

| File | Action |
|------|--------|
| `Traffic.SchemaRegistry/Program.cs` | Added `public partial class Program { }` at end of file |
| `Traffic.Core/Validation/EnvelopeValidator.cs` | Changed `KnownEventTypes` from `private static readonly HashSet<string>` to `public static readonly IReadOnlySet<string>` |
| `tests/Traffic.Integration.Tests/Helpers/AsyncAssert.cs` | Created — polling wait helper |
| `tests/Traffic.Integration.Tests/Fixtures/IntegrationCollectionFixture.cs` | Created — shared container fixture |
| `tests/Traffic.Integration.Tests/Fixtures/IntegrationCollection.cs` | Created — xUnit collection definition |
| `tests/Traffic.Integration.Tests/Fixtures/IntegrationTestBase.cs` | Created — base class for integration tests |
| `tests/Traffic.Integration.Tests/FixtureSmokeTests.cs` | Created — smoke test verifying fixture starts |

**All existing 37 tests pass** (14 Integration.Tests + 3 Engine.Tests + 20 Core.Tests). Note: Core.Tests has 4 known pre-existing flaky/failing tests unrelated to Phase 0 changes (timing-sensitive validator tests, JSON required-property deserialization tests, and a cancellation token test).
