# Traffic Analytics Platform

A .NET 9 event-driven platform for ingesting, processing, and visualizing vehicle detection telemetry from traffic cameras. Built with a contract-first, producer-interchangeable architecture using protobuf, RabbitMQ, PostgreSQL, and Docker Compose.

---

## Architecture Overview

```
                        ┌──────────────────────┐
                        │  Traffic.Simulator    │
                        │  (BackgroundService)  │
                        │  3 camera scenarios   │
                        └──────────┬───────────┘
                                   │ HTTP POST /api/v1/telemetry
                                   │ X-Api-Key header auth
                                   ▼
┌─────────────────────────────────────────────────────────────────┐
│                    Traffic.Ingestion.Proxy                       │
│  ASP.NET Core API (:5000, host-exposed — external producers OK) │
│  • Rate limiting (100 req/min per IP)                           │
│  • CORS (AllowDashboard)                                        │
│  • Swagger UI                                                   │
│  • API key authentication                                       │
│  • Schema version validation (via SchemaRegistry)               │
│  • Transactional outbox pattern (retry-capped, see below)       │
│  • OpenTelemetry tracing                                        │
└────────────────────────┬────────────────────────────────────────┘
                         │ reads outbox, publishes to RabbitMQ
                         ▼
┌─────────────────────────────────────────────────────────────────┐
│                         RabbitMQ                                 │
│  • traffic.telemetry.exchange → telemetry.processing.queue      │
│  • telemetry.retry.exchange → telemetry.retry.queue (TTL 30s)  │
│  • telemetry.dead-letter.exchange → telemetry.dead-letter.queue │
└────────────────────────┬────────────────────────────────────────┘
                         │ consumes
                         ▼
┌─────────────────────────────────────────────────────────────────┐
│                  Traffic.Analytics.Engine                        │
│  ASP.NET Core + BackgroundService (:5091)                       │
│  • Schema version validation (via SchemaRegistry)               │
│  • Idempotency dedup (processed_events table)                   │
│  • Permanent-failure fast path → DLQ immediately (no retry)     │
│  • Transient-failure retry (3 attempts, 30s TTL) → DLQ          │
│  • OpenTelemetry tracing (traceparent propagation)              │
└────────────────────────┬────────────────────────────────────────┘
                         │ writes
                         ▼
┌─────────────────────────────────────────────────────────────────┐
│                     PostgreSQL                                    │
│  • VehicleDetections (main analytics table, now source-tagged)  │
│  • poisoned_detections (DLQ audit)                              │
│  • processed_events (idempotency)                               │
│  • outbox_messages (transactional outbox, retry-capped)         │
│  • schema_registry (schema version tracking)                    │
└────────────────────────┬────────────────────────────────────────┘
                         │ reads (read-only)
                         ▼
┌─────────────────────────────────────────────────────────────────┐
│                    Traffic.Dashboard                             │
│  ASP.NET Core MVC (:8080, host-exposed)                         │
│  • Cookie-based auth (password-only)                            │
│  • Swagger UI                                                   │
│  • Read-only PostgreSQL queries                                 │
│  • Per-source detection breakdown + badges                      │
└─────────────────────────────────────────────────────────────────┘

┌─────────────────────────────────────────────────────────────────┐
│                  Traffic.SchemaRegistry                          │
│  ASP.NET Core API (:5092)                                       │
│  • POST /api/v1/schemas (register)                              │
│  • GET /api/v1/schemas/{name}/versions/{v}/compatibility        │
│  • GET /api/v1/schemas/{name}/versions                          │
│  • Seeds "VehicleDetected.v1" v1 at startup                     │
└─────────────────────────────────────────────────────────────────┘
```

---

## Fixes Applied (this working session)

The stack went from "never successfully completes a `docker compose up`" to a verified,
end-to-end working pipeline (Simulator → Ingestor → RabbitMQ → Analytics Engine →
Postgres → Dashboard) over the course of this session. In rough chronological order:

| # | Issue | Root Cause | Fix |
|---|-------|------------|-----|
| 1 | RabbitMQ `PRECONDITION_FAILED` on boot | `RetryQueue`'s `x-dead-letter-exchange` referenced `MainExchange` before it was declared | Declare `MainExchange` before `RetryQueue` (`TelemetryConsumerService.cs`) |
| 2 | AMQP type mismatch on retry TTL | `x-message-ttl` passed as `int`, spec requires `long` | Cast to `(long)_retryTtlMs` |
| 3 | RabbitMQ connection broke under Testcontainers | Hardcoded port `5672` in `RabbitMqTelemetryPublisher` | Read `RABBITMQ_PORT` env var, fallback `5672` |
| 4 | Simulator/Ingestor could silently disagree on API key | `ingestor` service in `docker-compose.yml` never set `Auth__ApiKey` (only `simulator` did); both matched only by coincidence via the same default fallback | Added `Auth__ApiKey=${AUTH_API_KEY:-dev-api-key-change-me}` to `ingestor` |
| 5 | Confusing NRE risk on missing DB config | `Engine`/`SchemaRegistry`/`Dashboard` `Program.cs` used `Get<DatabaseOptions>()!` (null-forgiving) instead of an explicit null check | Replaced with `if (dbOptions is null) throw new InvalidOperationException(...)` in all three |
| 6 | **Analytics Engine crashed on every boot** (`NullReferenceException` at startup) | `appsettings.Analytics.Engine.json` was never loaded — ASP.NET Core only auto-loads `appsettings.json`/`appsettings.{Environment}.json` by convention, and this file matches neither. `AnalyticsEngineOptions.Get<T>()!` on the missing section threw | Added `builder.Configuration.AddJsonFile("appsettings.Analytics.Engine.json", optional: true, ...)` |
| 7 | Config-precedence regression (introduced by fix #6) | The newly-added JSON file loaded *after* `CreateBuilder`'s default sources, so it out-prioritized docker-compose's env vars — `Database:ConnectionString` from the file (`TrafficDb`, wrong DB name) silently overrode the correct env var (`admin`) | Re-added `builder.Configuration.AddEnvironmentVariables()` *after* the JSON file so env vars always win over baked-in image defaults (Analytics Engine, Simulator) |
| 8 | **Every telemetry event permanently "incompatible," pipeline never delivers a single row** | `SchemaRegistry` seeded itself with schema name `"VehicleDetection"`, but the Simulator, `EnvelopeValidator.KnownEventTypes`, and every test mock use `"VehicleDetected.v1"` — the compatibility check could never match | Fixed the seed name in `SchemaRegistry/Program.cs`; updated `SchemaRegistryEndpointTests.cs` |
| 9 | `ConfigValidationTests` / test-harness config broken by fix #6/#7 | `appsettings.Analytics.Engine.json` still had baked-in `Database`/`RabbitMQ` values that beat `WebApplicationFactory`'s in-memory test config (a *third*, separate config-layering path from env vars) | Trimmed the file to only contain settings with no other legitimate source (`AnalyticsEngine:HealthPort`, `Retry:RetryDelayTtlMs`, `Logging`) |
| 10 | **DLQ / poison-message path fundamentally broken** — `poisoned_detections` permanently stuck at 0, `telemetry.retry.queue` grew without bound | A single `catch (Exception ex)` in `TelemetryConsumerService` routed *both* permanently-malformed payloads (bad protobuf, failed validation) and genuinely transient failures (SchemaRegistry down) through the same 3-retry-then-DLQ path. A malformed payload fails identically every retry, so it cycled forever and never reached the DLQ | Split the catch: `catch (JsonException ex)` → reject straight to DLQ, no retry. Everything else keeps the existing retry-with-backoff (reserved for real transient failures like `InvalidOperationException` on SchemaRegistry-unreachable) |
| 11 | Two tests encoded the old, buggy behavior | `FailureClassificationTests.ProtobufParseFailure_GoesToRetryQueue` / `DomainValidationFailure_EmptyCameraId_GoesToRetryQueue` asserted permanent failures land in the retry queue | Renamed/rewrote to assert straight-to-DLQ, no retry-queue detour |
| 12 | `simulator` always shown "unhealthy" even when working correctly | Shared `Dockerfile`'s blanket `HEALTHCHECK CMD curl -f http://localhost:5000/health` doesn't apply to non-HTTP background workers (`simulator`, `migrate`) | Removed the blanket `HEALTHCHECK` from the Dockerfile — the 4 services that *do* serve HTTP already declare their own correct healthcheck in `docker-compose.yml` |
| 13 | Dashboard unreachable from a host browser via `docker compose up` | `dashboard` service never had a `ports:` mapping in `docker-compose.yml` (confirmed via `git log` — never present in any commit); what previously "worked" was the local `dotnet run` dev profile (`launchSettings.json`, port 5158), not the Compose stack | Added `ports: ["8080:8080"]` to the `dashboard` service |
| 14 | Dead/misleading config files | `appsettings.Ingestion.Proxy.json` and `appsettings.Dashboard.json` were never loaded (same root cause as #6) — harmless only by coincidence, since every baked-in value happened to match the C# class defaults. Dashboard's file also had a **wrong** hardcoded `TrafficDb` connection string | Wired both up via `AddJsonFile` + `AddEnvironmentVariables` (env-vars-win pattern from fix #7); trimmed both files to only `Logging`/`AllowedHosts` — everything else (`Database`, `RabbitMQ`, `Auth`, `IngestionProxy:BaseUrl`) must come from the environment |
| 15 | Outbox relay retried permanently-broken rows forever, every ~2s, with no ceiling | `OutboxRelayService.ProcessBatchAsync`'s `SELECT` had no upper bound on `retry_count` | Added `MaxRetryCount = 5` and `AND retry_count < @maxRetryCount` to the `SELECT`, plus a clear "giving up" log line when a row crosses the threshold |
| 16 | No way to tell which source produced a detection, or verify a new source is working | `EventEnvelope.ProducerId` already existed end-to-end but was discarded before `VehicleDetections` was written — only `processed_events` (dedup only) retained it | New migration `0002_add_producer_id_to_vehicle_detections.sql`; wired `envelope.ProducerId` through `SaveDetectionToDatabaseAsync`; Dashboard now shows a per-source breakdown card + a Source badge per row (`Traffic.Dashboard/Models/DetectionRow.cs`, `TelemetryService.GetDetectionCountsBySourceAsync`); verified live by POSTing a synthetic `"test-new-source"` detection directly and confirming it landed distinctly (`SELECT ProducerId, COUNT(*) ... GROUP BY ProducerId`) without disturbing existing data |
| 17 | `EnginePrimaryPathTests` crashed the test host in CI only (`ObjectDisposedException` on `TestServer`) | Analytics Engine's `RabbitMqOptions` had **no `Port` property at all** — its `ConnectionFactory` always fell back to RabbitMQ.Client's hardcoded default (`5672`). The test fixture's RabbitMQ Testcontainer binds to a random host port, so the real background `TelemetryConsumerService` (started because this test boots the real `Program.cs` via `WebApplicationFactory`) failed to connect; the unhandled exception in the `BackgroundService` triggered .NET's default `BackgroundServiceExceptionBehavior.StopHost`, tearing down the host mid-request. Passed locally only by coincidence (a real broker left listening on host port 5672 from an earlier `docker compose up` session) | Added `RabbitMqOptions.Port` (default `5672`, zero behavior change for docker-compose), wired it into `Program.cs`'s `ConnectionFactory`, had the test pass `RabbitMQ:Port = _fixture.RmqPort` |
| 18 | Same two tests then failed with `500` instead of crashing | Fixing #17 let the connection succeed far enough to reach queue declaration — exposing that `EnginePrimaryPathTests` was the *only* class in its shared xUnit collection that never reset RabbitMQ's durable queues before running. Every sibling class declares the retry queue with a different `Retry:RetryDelayTtlMs` (100/2000/5000ms) and calls `_fixture.ResetRabbitMqAsync()` first; this class used the un-overridden default (30000ms) and never reset, so it inherited whatever ttl a prior class left — RabbitMQ rejects redeclaring a durable queue with different arguments (`PRECONDITION_FAILED`), crashing the background service again | Implemented `IAsyncLifetime` on `EnginePrimaryPathTests`, calling `_fixture.ResetRabbitMqAsync()` in `InitializeAsync()`, matching every sibling class's existing pattern |
| 19 | `FullPipeline_HappyPath` occasionally timed out in CI (never locally in isolation) | Its `AsyncAssert.WaitAsync` used the 15s default, too tight for its actual path (HTTP → outbox → `OutboxRelayService`'s ~2s poll → RabbitMQ → Engine consumer → DB write) under GitHub Actions' more constrained, shared 2-vCPU runner | Widened this one assertion's timeout to 30s |

All 129 tests pass (`Traffic.Core.Tests` 44, `Traffic.Dashboard.Tests` 5,
`Traffic.Simulator.Tests` 13, `Traffic.Analytics.Engine.Tests` 17,
`Traffic.Integration.Tests` 50), **both locally and in GitHub Actions CI** — confirmed
green end-to-end after fixes #17-19 above. Full `docker compose up --build` verified
live: all containers healthy, real detections flowing into `VehicleDetections`, poison
messages correctly landing in `poisoned_detections`, a synthetic new source
correctly tagged and visible on the Dashboard.

---

## Service Catalog

### 1. Traffic.Core (Class Library)

**Single source of truth** for all shared contracts, messaging topology, validation, and serialization.

| File | Purpose |
|------|---------|
| `Protos/contracts.proto` | Protobuf v1: `VehicleDetection`, `VehicleType` enum, `BoundingBox` |
| `Messages/EventEnvelope.cs` | Generic envelope: EventType, EventId, IdempotencyKey, ProducerId, Payload, SchemaVersion, etc. Factory method `Create()` with validation |
| `Messaging/Topology.cs` | RabbitMQ exchange/queue/routing-key constants: main, retry (30s TTL), dead-letter |
| `Validation/EnvelopeValidator.cs` | 1 MB max payload, future-timestamp rejection (±5 min tolerance), known-event-type check (`KnownEventTypes = ["VehicleDetected.v1"]`) |
| `Serialization/EventSerializer.cs` | Envelope-to-JSON (writer) and protobuf (payload) serialization |
| `Enums/ContentTypes.cs` | `Protobuf = "application/x-protobuf"`, `Json = "application/json"` |
| `Clients/ISchemaRegistryClient.cs` | Interface for schema compatibility checks (impl uses HttpClient) |
| `VersionInfo.cs` | `CurrentSchemaVersion = 1`, assembly version |

**Proto contract** (`contracts.proto`):
- Package: `traffic.core.v1`, C# namespace: `Traffic.Core.Models`
- `VehicleType` enum: `UNSPECIFIED=0`, `CAR=1`, `TRUCK=2`, `MOTORCYCLE=3`, `BUS=4`
- `VehicleDetection`: event_id, camera_id, timestamp, vehicle_type, confidence, bounding_box, tripwire_id
- **`ProducerId` is deliberately not part of this proto** — it's envelope-level metadata (see `EventEnvelope`), not part of the versioned wire contract tracked by SchemaRegistry. It's persisted separately as a plain DB column.
- Reserved fields 8–15 for future evolution

### 2. Traffic.Simulator (Background Service)

**Deterministic contractual producer** that simulates traffic cameras with configurable scenarios. Sends every envelope with `ProducerId = "simulator"`.

| Feature | Detail |
|---------|--------|
| **Scenarios** | `RushHour`, `QuietRoad`, `Highway` — each with weighted vehicle-type distributions, bounding-box ranges, and confidence levels |
| **RushHour** | Car 50%, Truck 25%, Motorcycle 15%, Bus 10%; Confidence 0.70–0.99 |
| **QuietRoad** | Car 70%, Truck 10%, Motorcycle 15%, Bus 5%; Confidence 0.50–0.95 |
| **Highway** | Car 35%, Truck 40%, Motorcycle 5%, Bus 20%; Confidence 0.80–0.99 |
| **Chaos injection** | Every 5th message sends a corrupted JSON payload with `ContentType = "application/json"` to test downstream poison-message handling |
| **HttpClient** | Created once per camera stream via `IHttpClientFactory` (not per-message) |
| **Graceful shutdown** | `CancellationToken` passed to `Task.Delay`/`SendAsync`; `OperationCanceledException` handled |
| **Config** | `appsettings.Simulator.json` loaded via `ConfigureAppConfiguration`, environment variables layered on top (env wins); 3 cameras with IDs, scenarios, and intervals |

### 3. Traffic.Ingestion.Proxy (ASP.NET Core API)

**API gateway** for all inbound telemetry. Validates, rate-limits, and persists via transactional outbox. **Host-exposed on port 5000** — reachable both inside the Compose network (`ingestor:5000`) and from external producers on the host's network (e.g. a phone on the same LAN, see `Spec_sheet.md`), not just from the Dashboard's CORS-allowed origins.

| Feature | Detail |
|---------|--------|
| **Route** | `POST /api/v1/telemetry` (authenticated, rate-limited) |
| **Auth** | `X-Api-Key` header validated by `ApiKeyAuthenticationHandler` against `Auth__ApiKey` env var — one shared secret for every caller (no per-device identity today) |
| **Rate limiting** | Fixed window: 100 requests/min per IP, queue of 5. Authenticated overflow is still written to the outbox (with a `429` response) rather than dropped |
| **CORS** | `AllowDashboard` policy for dashboard origins |
| **Swagger** | `/swagger` UI in all environments |
| **Outbox** | Writes `EventEnvelope` JSON to `outbox_messages` table; `OutboxRelayService` polls + publishes to RabbitMQ, capped at `MaxRetryCount = 5` attempts per row |
| **Deferral** | Schema Registry unreachable → 15s cooldown, `deferred_at`/`defer_count` updated per poll. Incompatible schema → 5 min cooldown, logged once on first occurrence |
| **Schema validation** | Before publishing to RabbitMQ, checks `SchemaVersion` vs. Schema Registry; defers incompatible/unreachable messages |
| **Tracing** | OpenTelemetry with `AspNetCoreInstrumentation` + `ConsoleExporter` |
| **Port** | `5000` (host-exposed: `0.0.0.0:5000->5000`) |

**Endpoints:**
- `POST /api/v1/telemetry` — Submit an `EventEnvelope` (requires API key)
- `GET /health` — Health check (used by Docker healthcheck)
- `GET /ready` — Readiness check

### 4. Traffic.Analytics.Engine (ASP.NET Core + BackgroundService)

**Idempotent consumer** that processes telemetry from RabbitMQ, validates, deduplicates, and persists to PostgreSQL.

| Feature | Detail |
|---------|--------|
| **Consumption** | Main queue with prefetch=1 |
| **Idempotency** | `processed_events` table with `ON CONFLICT (idempotency_key) DO NOTHING` |
| **Schema validation** | Checks `SchemaVersion` vs. Schema Registry before processing; rejects incompatible straight to DLQ |
| **Failure classification** | `JsonException` (bad envelope, bad protobuf, failed domain validation) = permanent → straight to DLQ, no retry. Everything else (e.g. SchemaRegistry unreachable) = transient → 3 retries via 30s TTL retry queue, then DLQ |
| **Persistence** | `SaveDetectionToDatabaseAsync(detection, envelope.ProducerId)` — every row is tagged with its source |
| **Tracing** | OpenTelemetry with `ActivitySource("Traffic.Analytics.Engine")`, reads `traceparent` from message headers for distributed trace propagation |
| **Port** | `5091` (health endpoint only) |

**RabbitMQ topology (declared at startup, `MainExchange` before `RetryQueue` — order matters):**
```
traffic.telemetry.exchange (direct)
  └── telemetry.processing.queue (DLX → telemetry.dead-letter.exchange)
       └── consumers (prefetch=1)

telemetry.retry.exchange (direct)
  └── telemetry.retry.queue (TTL 30s, DLX → traffic.telemetry.exchange)

telemetry.dead-letter.exchange (direct)
  └── telemetry.dead-letter.queue
```

**Endpoints:**
- `GET /health` — Health check
- `GET /ready` — Readiness check

### 5. Traffic.Dashboard (ASP.NET Core MVC)

**Read-only web dashboard** for visualizing vehicle detection data. Host-exposed at `:8080`.

| Feature | Detail |
|---------|--------|
| **Auth** | Cookie-based; password-only login at `/Auth/Login` (env var `Auth__DashboardPassword`) |
| **Data** | Read-only queries against `VehicleDetections` — total count, busiest camera, vehicle-type breakdown, **per-source breakdown**, recent detections (with source badge per row) |
| **Swagger** | `/swagger` UI |
| **Port** | `8080` (host-exposed: `0.0.0.0:8080->8080`) |

`DetectionRow` (`Models/DetectionRow.cs`) is a **Dashboard-only** display type — deliberately
not the protobuf `VehicleDetection`, since `ProducerId` isn't part of that versioned wire
contract.

### 6. Traffic.SchemaRegistry (ASP.NET Core API)

**Lightweight schema registry** for runtime contract validation between producers and consumers.

| Feature | Detail |
|---------|--------|
| **Storage** | `schema_registry` table in PostgreSQL |
| **Seeding** | Registers `"VehicleDetected.v1"` v1 on startup — must match `EnvelopeValidator.KnownEventTypes` and every producer's `EventType` exactly |
| **Compatibility** | Registered = compatible (simple existence check; can evolve to full forward/backward) |
| **Port** | `5092` (container-internal only) |

**Endpoints:**
- `POST /api/v1/schemas` — Register a new schema (name, version, schema_text)
- `GET /api/v1/schemas/{name}/versions/{version}/compatibility` — Check if a version is registered and compatible
- `GET /api/v1/schemas/{name}/versions` — List all versions of a schema
- `GET /health` — Health check
- `GET /ready` — Readiness check

### 7. Traffic.Database.Migrations (Console App)

**DbUp-based schema migration tool** that applies SQL migration scripts to PostgreSQL. Runs as a one-shot container in `docker-compose` before any app service starts (gated via `depends_on: condition: service_completed_successfully`), and is also used by test classes to create the schema in Testcontainers-based integration tests.

| Feature | Detail |
|---------|--------|
| **Migration engine** | DbUp v5.0.40 with `dbup-postgresql` |
| **Script source** | Embedded resource, `<EmbeddedResource Include="..\db\migrations\*.sql">` — any new `.sql` file dropped in `db/migrations/` is picked up automatically, applied in filename order |
| **Entry point** | `Program.cs` accepts `--connection-string="..."` |
| **Shared helper** | `DbUpRunner.Run(connectionString)` — used by all integration test classes that need a real schema |
| **Idempotent** | `IF NOT EXISTS` on all DDL; DbUp tracks applied scripts in its own journal table |

### 8. Test Projects

| Project | Type | Tests | Notes |
|---------|------|-------|-------|
| `tests/Traffic.Core.Tests` | xUnit | 44 | Envelope creation, protobuf round-trip, topology constants, validator rules |
| `tests/Traffic.Dashboard.Tests` | xUnit | 5 | Auth flow, open-redirect guard, `TelemetryService` query shape |
| `tests/Traffic.Simulator.Tests` | xUnit | 13 | Scenario generators, weighted distributions |
| `tests/Traffic.Analytics.Engine.Tests` | xUnit | 17 | Black-box (Postgres+RabbitMQ+WireMock): happy path, DLQ, retry classification, idempotency, ProducerId round-trip |
| `tests/Traffic.Integration.Tests` | xUnit | 50 | Full multi-hop pipeline, config validation, CORS, crash recovery, outbox relay, schema registry |

All 129 currently pass, locally and in CI. `FullPipeline_HappyPath` in
`Traffic.Integration.Tests` used to occasionally time out under CI's more resource-constrained
runner (fix #19 above widened its assertion timeout from 15s to 30s to account for this).

---

## Database Schema (`db/migrations/`)

Schema is applied via **DbUp migrations** at container startup (`migrate` service) and in
integration test `InitializeAsync()`. All DDL uses `IF NOT EXISTS` for idempotency.

**`0001_initial_schema.sql`** — original schema:

```sql
CREATE TABLE IF NOT EXISTS VehicleDetections (
    id BIGSERIAL PRIMARY KEY,
    EventId VARCHAR(255),
    CameraId VARCHAR(255) NOT NULL,
    Timestamp TIMESTAMP NOT NULL,
    VehicleType VARCHAR(50) NOT NULL,
    Confidence DOUBLE PRECISION NOT NULL,
    TripwireId VARCHAR(255),
    BboxX INTEGER, BboxY INTEGER, BboxWidth INTEGER, BboxHeight INTEGER
);
CREATE INDEX IF NOT EXISTS idx_vehicle_detections_camera_timestamp ON VehicleDetections (CameraId, Timestamp);

CREATE TABLE IF NOT EXISTS poisoned_detections (
    id UUID PRIMARY KEY,
    raw_payload TEXT NOT NULL,
    exception_message TEXT NOT NULL,
    quarantined_at TIMESTAMP NOT NULL
);

CREATE TABLE IF NOT EXISTS processed_events (
    idempotency_key UUID PRIMARY KEY,
    event_id VARCHAR(255) NOT NULL,
    event_type VARCHAR(100) NOT NULL,
    producer_id VARCHAR(100) NOT NULL,
    produced_at TIMESTAMP NOT NULL,
    processed_at TIMESTAMP NOT NULL DEFAULT NOW()
);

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

CREATE TABLE IF NOT EXISTS schema_registry (
    id SERIAL PRIMARY KEY,
    name VARCHAR(255) NOT NULL,
    version INT NOT NULL,
    schema_text TEXT NOT NULL,
    created_at TIMESTAMP NOT NULL DEFAULT NOW(),
    UNIQUE(name, version)
);
```

**`0002_add_producer_id_to_vehicle_detections.sql`** — source tagging:

```sql
ALTER TABLE VehicleDetections ADD COLUMN IF NOT EXISTS ProducerId VARCHAR(100) NOT NULL DEFAULT 'unknown';
CREATE INDEX IF NOT EXISTS idx_vehicle_detections_producer_id ON VehicleDetections (ProducerId);
```

Pre-existing rows (from before this migration ran) get backfilled to `'unknown'` —
verified live: old data safely defaulted, new data correctly tagged (`'simulator'`,
or whatever a new producer sends).

---

## Configuration Pattern

All services use `IOptions<T>` POCOs with `ValidateOnStart()`. Configuration source
ordering matters and follows one consistent rule everywhere:

**Baked-in JSON defaults (image-local) → environment variables (docker-compose) always win.**

For services with a non-standard-named settings file (`appsettings.Analytics.Engine.json`,
`appsettings.Ingestion.Proxy.json`, `appsettings.Dashboard.json` — none of which
ASP.NET Core auto-loads by convention), `Program.cs` explicitly does:

```csharp
builder.Configuration.AddJsonFile("appsettings.<Name>.json", optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables();
```

in that order, so the environment always overrides the file. Each of those JSON files
is deliberately trimmed to **only** contain settings with no other legitimate source
(health ports, retry delays, log levels) — `Database`, `RabbitMQ`, and `Auth` values
must always come from docker-compose/env vars, never be baked into the image.
`Traffic.Simulator` follows the same pattern via `Host.CreateDefaultBuilder().ConfigureAppConfiguration(...)`.
`Traffic.SchemaRegistry` uses the standard `appsettings.json` name, so it's auto-loaded
with no extra wiring needed.

Container env vars use `__` (double underscore) as the section-key separator (e.g.,
`Database__ConnectionString`).

| Config Section | Used By | Key Properties |
|----------------|---------|----------------|
| `IngestionProxy:BaseUrl` | Simulator | Target URL for the Ingestion Proxy (default: `http://ingestor:5000`) |
| `Auth` | Simulator, Proxy, Dashboard | `ApiKey` (shared secret, all producers), `DashboardPassword` |
| `RabbitMQ` | Proxy, Engine | `Host`, `QueueName` (Proxy); `Host`, `Port` (Engine — default `5672`, only ever overridden by tests pointing at a Testcontainers-mapped random port) |
| `Database` | Proxy, Engine, Dashboard, SchemaRegistry | `ConnectionString` — required, fails fast if missing/empty |
| `AnalyticsEngine` | Engine | `HealthPort` (default: `5091`) |
| `Retry` | Engine | `RetryDelayTtlMs` (default: `30000`) |
| `Simulator` | Simulator | `Cameras[]` (3 cameras), `RandomSeed` |
| `SchemaRegistry` | SchemaRegistry | `Port` (default: `5092`) |
| `SchemaRegistry:BaseUrl` | Proxy, Engine | URL of schema registry service |

---

## Docker & Deployment

### Shared Dockerfile

A single `Dockerfile` builds all services using `ARG PROJECT_PATH`:

```
Stage 1 (build):  mcr.microsoft.com/dotnet/sdk:9.0
  - Cache layer: copies only .csproj files for `dotnet restore`
  - Build layer: copies all source, runs `dotnet publish -c Release`
Stage 2 (runtime): mcr.microsoft.com/dotnet/aspnet:9.0
  - Installs `curl` (used by the HTTP services' compose-level healthchecks)
  - Copies published output
  - Runs as `USER app` (non-root)
  - No blanket HEALTHCHECK — HTTP services declare their own in docker-compose.yml;
    background workers (simulator, migrate) intentionally have none
```

Base images pinned to SHA256 digests for reproducible builds.

### Docker Compose

Eight services defined in `docker-compose.yml`:

| Service | Port (host) | Depends On | Healthcheck |
|---------|------|-----------|-------------|
| `db` (PostgreSQL) | 5432 | — | `pg_isready` |
| `rabbitmq` (3-management) | 5672, 15672 | — | `rabbitmq-diagnostics check_port_connectivity` |
| `migrate` (DbUp) | — | db (healthy) | — (one-shot, `service_completed_successfully`) |
| `simulator` | — (not exposed) | ingestor, rabbitmq | none (non-HTTP worker) |
| `schema-registry` | — (not exposed) | db, migrate (completed) | `curl :5092/health` |
| `ingestor` | **5000** | rabbitmq, schema-registry, migrate (completed) | `curl :5000/health` |
| `analytics-engine` | — (not exposed) | db, rabbitmq, schema-registry, migrate (completed) | `curl :5091/health` |
| `dashboard` | **8080** | analytics-engine, db, migrate (completed) | `curl :8080/health` |

`db`, `rabbitmq` (management UI), `dashboard`, and `ingestor` are reachable from the
host — `ingestor`'s port was opened specifically so external producers (e.g. a phone
app talking real telemetry, not just the in-network Simulator) can reach
`POST /api/v1/telemetry` directly. `schema-registry` and `analytics-engine` remain
internal-only by design — reach them via `docker compose exec <service> curl ...` if
you need to hit them directly for testing.

**`simulator` is opt-in via a Compose profile** (`profiles: ["simulator"]`) — a plain
`docker compose up` brings up everything *except* the simulator, so real producers
(e.g. the Flutter mobile client, see `Spec_sheet.md`) aren't mixed with synthetic
test traffic. Add it back explicitly with
`docker compose --profile simulator up --build -d` when you want synthetic load
again. No other service depends on it, so nothing else is affected either way.

`pgdata` is a named volume — `docker compose down` preserves it; use
`docker compose down -v` to wipe the database back to empty and let migrations
recreate everything from scratch on the next `up`.

### CI Pipeline (`.github/workflows/ci.yml`)

Triggered on push/PR to `main`/`master`. Three jobs: `build` → (`test-unit`,
`test-integration` in parallel) → `e2e`. **Confirmed fully green** after the fixes in
this document's table (#17-19 specifically were CI-only failures, invisible locally).

- **`build`**: `actions/checkout@v7`, `actions/setup-dotnet@v5` (.NET 9.0.x),
  `dotnet restore`, `dotnet build --no-restore -c Release`.
- **`test-unit`** (no Docker required): `Traffic.Core.Tests` (44), `Traffic.Simulator.Tests`
  (13).
- **`test-integration`** (needs Docker): validates the DB migration against a throwaway
  PG container first, then `Traffic.Integration.Tests` (50), `Traffic.Analytics.Engine.Tests`
  (17), `Traffic.Dashboard.Tests` (5) — in that order; a failure in an earlier step
  stops the job before later ones run, which is why a `Traffic.Integration.Tests`
  flake could mask an unrelated `Traffic.Analytics.Engine.Tests` result in the same run.
- **`e2e`**: `docker compose build` (all service images), then
  `docker compose -f docker-compose.test.yml up --build --abort-on-container-exit`.

---

## Security

| Layer | Mechanism |
|-------|-----------|
| **Ingestion API** | `X-Api-Key` header validated by `ApiKeyAuthenticationHandler` — one shared secret for every producer today, no per-device identity/authentication |
| **Dashboard** | Cookie auth, password-only login (no username) |
| **Docker runtime** | `USER app` (non-root) in all service containers |
| **Base images** | SHA256-pinned digests |
| **DB credentials** | Environment variables (`POSTGRES_USER`, `POSTGRES_PASSWORD`) |
| **Secrets** | `.env` file excluded via `.dockerignore` |
| **Source/producer identity** | Self-declared via `ProducerId` in the envelope, trusted as-is (no allow-list, no per-source credential). Fine for a hobby project's current threat model; would need per-source API keys if that ever needed to be adversarially robust |

---

## Observability

### OpenTelemetry Tracing

| Service | Instrumentation |
|---------|----------------|
| Ingestion Proxy | `AddAspNetCoreInstrumentation()` + `AddConsoleExporter()` |
| Analytics Engine | `AddAspNetCoreInstrumentation()` + `AddSource("Traffic.Analytics.Engine")` + `AddConsoleExporter()` |

**Distributed trace propagation:**
- `RabbitMqTelemetryPublisher` injects `Activity.Current?.Id` as `traceparent` header into RabbitMQ messages
- `TelemetryConsumerService` reads `traceparent` from message headers and sets `Activity.SetParentId()` to continue the trace span

### Verifying a new telemetry source works

Since `ProducerId` is now persisted on every `VehicleDetections` row, checking whether a
new source (a phone app, a Raspberry Pi client, or anything else POSTing to
`/api/v1/telemetry` with the shared API key) is working is a one-line check — no reset
or data wipe needed, since old and new data are already distinguishable by source:

```sql
SELECT ProducerId, COUNT(*) FROM VehicleDetections GROUP BY ProducerId ORDER BY COUNT(*) DESC;
```

or visually, via the Dashboard's "Detections by Source" card.

---

## Key Design Decisions

| Decision | Rationale |
|----------|-----------|
| **Contract-first with protobuf** | `.proto` is the single source of truth; C# codegen is a build artifact; other languages/consumers use `.proto` directly via `protoc` |
| **Transactional outbox** | Prevents dual-write problems: write to DB + publish to queue in one transaction; `OutboxRelayService` polls and publishes reliably, capped at 5 retries per row so a permanently-broken row can't loop forever |
| **Idempotency via DB** | `processed_events` with `ON CONFLICT DO NOTHING` ensures at-most-once processing without distributed locking |
| **Retry only for transient failures** | Permanently-malformed messages (`JsonException`) go straight to DLQ — retrying a payload that will never parse just wastes time. Retry-with-backoff is reserved for genuinely transient conditions (e.g. SchemaRegistry momentarily unreachable) |
| **Schema Registry** | Lightweight PostgreSQL-backed version tracking; proxy validates on publish, engine validates on consume; registered = compatible for v1. Seed name must exactly match every producer's `EventType` string (`"VehicleDetected.v1"`) — this was a real, fully-blocking bug once |
| **Source tagging, single shared table** | `ProducerId` persisted as a plain column on `VehicleDetections` rather than separate tables/schemas per source — simplest option that still makes any source's data fully identifiable and filterable |
| **Trust self-declared producer identity** | No per-source authentication built (yet) — matches the project's current threat model; documented as the first thing to harden if that ever changes |
| **Config: env vars always beat baked-in JSON** | Any service loading a non-standard-named settings file explicitly re-adds `AddEnvironmentVariables()` after it, so docker-compose overrides are never silently shadowed by image defaults — this exact class of bug caused two separate real outages this session |
| **Build once, deploy many** | Single `Dockerfile` with `ARG PROJECT_PATH` + `IConfiguration`/`IOptions<T>` env-var override; no per-service Dockerfile drift |
| **Fail-fast configuration** | `ValidateOnStart()` + explicit null checks on connection strings prevent silent misconfiguration |
| **Graceful shutdown** | `CancellationToken` in `BackgroundService.ExecuteAsync`, `try/finally` for cleanup logging |
| **Test classes sharing a durable-resource fixture must all reset it themselves** | RabbitMQ queues declared by `TelemetryConsumerService` are durable and persist for the whole `EngineCollectionFixture` container lifetime; different test classes in the same xUnit collection use different `Retry:RetryDelayTtlMs` values. One class (`EnginePrimaryPathTests`) skipped the `_fixture.ResetRabbitMqAsync()` convention every sibling class follows, which was invisible until an unrelated fix (RabbitMQ port config) let its connection actually succeed far enough to hit the resulting `PRECONDITION_FAILED` — CI-only, unreproducible locally by design of the bug, not by bad luck |
| **Cross-camera detections** | Detections are per-camera sighting events, not deduplicated across cameras. Cross-camera vehicle re-identification is out of scope — it requires visual re-identification, not timestamp/proximity heuristics, and was deliberately excluded to keep scope on ingestion/processing architecture |

---

## Directory Structure

```
TrafficAnalyticsSystem/
├── .github/workflows/ci.yml          # CI pipeline
├── .dockerignore                     # Docker build exclusions
├── .env                              # Local env vars (gitignored)
├── Dockerfile                        # Shared multi-stage build (no blanket HEALTHCHECK)
├── Dockerfile.test                   # CI test runner image
├── ProjectStructure.md               # This file
├── Spec_sheet.md                     # Flutter mobile client build spec
├── docker-compose.yml                # Full stack (dashboard :8080, ingestor :5000 host-exposed;
│                                      #   simulator is opt-in via `--profile simulator`)
├── docker-compose.test.yml           # CI integration test
├── db/
│   └── migrations/
│       ├── 0001_initial_schema.sql               # Original schema
│       └── 0002_add_producer_id_to_vehicle_detections.sql  # Source tagging
├── Traffic.Core/                     # Shared library
│   ├── Protos/contracts.proto
│   ├── Messages/EventEnvelope.cs
│   ├── Messaging/Topology.cs
│   ├── Validation/EnvelopeValidator.cs
│   ├── Serialization/EventSerializer.cs
│   ├── Clients/ISchemaRegistryClient.cs
│   ├── Clients/SchemaRegistryClient.cs
│   ├── Enums/ContentTypes.cs
│   └── VersionInfo.cs
├── Traffic.Database.Migrations/      # DbUp schema migration tool
│   ├── DbUpRunner.cs                 # Shared helper (used by tests)
│   ├── Program.cs                    # CLI: --connection-string="..."
│   └── Traffic.Database.Migrations.csproj
├── Traffic.Simulator/                # Background producer
│   ├── Services/
│   │   ├── CameraSimulationService.cs
│   │   └── ScenarioGenerators.cs
│   ├── Configuration/SimulatorOptions.cs
│   ├── appsettings.Simulator.json
│   └── Program.cs
├── Traffic.Ingestion.Proxy/          # API gateway
│   ├── Services/
│   │   ├── OutboxRelayService.cs     # Retry-capped (MaxRetryCount = 5)
│   │   ├── OutboxWriter.cs
│   │   ├── RabbitMqTelemetryPublisher.cs
│   │   └── ApiKeyAuthenticationHandler.cs
│   ├── Configuration/
│   │   └── IngestionProxyOptions.cs
│   ├── appsettings.Ingestion.Proxy.json  # Trimmed: Logging/AllowedHosts only
│   └── Program.cs
├── Traffic.Analytics.Engine/         # Stream processor
│   ├── Services/
│   │   └── TelemetryConsumerService.cs   # Split catch: permanent → DLQ, transient → retry
│   ├── Configuration/
│   │   └── AnalyticsEngineOptions.cs # RabbitMqOptions gained a Port property (CI fix)
│   ├── appsettings.Analytics.Engine.json # Trimmed: HealthPort/Retry/Logging only
│   └── Program.cs
├── Traffic.Dashboard/                # Web UI
│   ├── Controllers/
│   │   └── AuthController.cs
│   ├── Models/
│   │   ├── DashboardViewModel.cs     # + SourceCounts
│   │   └── DetectionRow.cs           # New: Dashboard-only display type
│   ├── Services/TelemetryService.cs  # + GetDetectionCountsBySourceAsync
│   ├── Views/Dashboard/
│   │   ├── _DashboardContent.cshtml  # + "Detections by Source" card
│   │   └── _DetectionTable.cshtml    # + Source badge column
│   ├── Configuration/
│   │   └── DashboardOptions.cs
│   ├── appsettings.Dashboard.json    # Trimmed: Logging/AllowedHosts only
│   └── Program.cs
├── Traffic.SchemaRegistry/           # Schema registry
│   ├── Services/SchemaRepository.cs
│   ├── Configuration/SchemaRegistryOptions.cs
│   ├── Models/SchemaEntry.cs
│   └── Program.cs                    # Seeds "VehicleDetected.v1" (not "VehicleDetection")
└── tests/
    ├── Traffic.Core.Tests/               # 44 unit tests
    ├── Traffic.Dashboard.Tests/          # 5 tests
    ├── Traffic.Simulator.Tests/          # 13 tests
    ├── Traffic.Analytics.Engine.Tests/   # 17 black-box tests (incl. ProducerId round-trip)
    └── Traffic.Integration.Tests/        # 50 integration tests
```
