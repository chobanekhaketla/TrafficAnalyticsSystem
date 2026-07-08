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
│  ASP.NET Core API (:5000)                                       │
│  • Rate limiting (100 req/min per IP)                           │
│  • CORS (AllowDashboard)                                        │
│  • Swagger UI                                                   │
│  • API key authentication                                       │
│  • Schema version validation (via SchemaRegistry)               │
│  • Transactional outbox pattern                                 │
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
│  • Retry (3 attempts, 30s TTL)                                  │
│  • DLQ / poison message logging                                 │
│  • OpenTelemetry tracing (traceparent propagation)              │
└────────────────────────┬────────────────────────────────────────┘
                         │ writes
                         ▼
┌─────────────────────────────────────────────────────────────────┐
│                     PostgreSQL                                    │
│  • VehicleDetections (main analytics table)                     │
│  • poisoned_detections (DLQ audit)                              │
│  • processed_events (idempotency)                               │
│  • outbox_messages (transactional outbox)                       │
│  • schema_registry (schema version tracking)                    │
└────────────────────────┬────────────────────────────────────────┘
                         │ reads (read-only)
                         ▼
┌─────────────────────────────────────────────────────────────────┐
│                    Traffic.Dashboard                             │
│  ASP.NET Core MVC (:8080)                                       │
│  • Cookie-based auth (password-only)                            │
│  • Swagger UI                                                   │
│  • Read-only PostgreSQL queries                                 │
└─────────────────────────────────────────────────────────────────┘

┌─────────────────────────────────────────────────────────────────┐
│                  Traffic.SchemaRegistry                          │
│  ASP.NET Core API (:5092)                                       │
│  • POST /api/v1/schemas (register)                              │
│  • GET /api/v1/schemas/{name}/versions/{v}/compatibility        │
│  • GET /api/v1/schemas/{name}/versions                          │
│  • Seeds VehicleDetection v1 at startup                         │
└─────────────────────────────────────────────────────────────────┘
```

---

## Service Catalog

### 1. Traffic.Core (Class Library)

**Single source of truth** for all shared contracts, messaging topology, validation, and serialization.

| File | Purpose |
|------|---------|
| `Protos/contracts.proto` | Protobuf v1: `VehicleDetection`, `VehicleType` enum, `BoundingBox` |
| `Messages/EventEnvelope.cs` | Generic envelope: EventType, EventId, IdempotencyKey, Payload, SchemaVersion, etc. Factory method `Create()` with validation |
| `Messaging/Topology.cs` | RabbitMQ exchange/queue/routing-key constants: main, retry (30s TTL), dead-letter |
| `Validation/EnvelopeValidator.cs` | 1 MB max payload, future-timestamp rejection (±5 min tolerance), known-event-type check |
| `Serialization/EventSerializer.cs` | Envelope-to-JSON (writer) and protobuf (payload) serialization |
| `Enums/ContentTypes.cs` | `Protobuf = "application/x-protobuf"`, `Json = "application/json"` |
| `Clients/ISchemaRegistryClient.cs` | Interface for schema compatibility checks (impl uses HttpClient) |
| `VersionInfo.cs` | `CurrentSchemaVersion = 1`, assembly version |

**Proto contract** (`contracts.proto`):
- Package: `traffic.core.v1`, C# namespace: `Traffic.Core.Models`
- `VehicleType` enum: `UNSPECIFIED=0`, `CAR=1`, `TRUCK=2`, `MOTORCYCLE=3`, `BUS=4`
- `VehicleDetection`: event_id, camera_id, timestamp, vehicle_type, confidence, bounding_box, tripwire_id
- Reserved fields 8–15 for future evolution

### 2. Traffic.Simulator (Background Service)

**Deterministic contractual producer** that simulates traffic cameras with configurable scenarios.

| Feature | Detail |
|---------|--------|
| **Scenarios** | `RushHour`, `QuietRoad`, `Highway` — each with weighted vehicle-type distributions, bounding-box ranges, and confidence levels |
| **RushHour** | Car 50%, Truck 25%, Motorcycle 15%, Bus 10%; Confidence 0.70–0.99 |
| **QuietRoad** | Car 70%, Truck 10%, Motorcycle 15%, Bus 5%; Confidence 0.50–0.95 |
| **Highway** | Car 35%, Truck 40%, Motorcycle 5%, Bus 20%; Confidence 0.80–0.99 |
| **Chaos injection** | Every 5th message sends a corrupted JSON payload with `ContentType = "application/json"` to test downstream resilience |
| **HttpClient** | Created once per camera stream via `IHttpClientFactory` (not per-message) |
| **Graceful shutdown** | `CancellationToken` passed to `Task.Delay`/`SendAsync`; `OperationCanceledException` handled |
| **Config** | `appsettings.Simulator.json` loaded via `ConfigureAppConfiguration`; 3 cameras with IDs, scenarios, and intervals (defaults in code) |

**Scenario weight distribution:**

| Scenario | Car | Truck | Motorcycle | Bus |
|----------|-----|-------|------------|-----|
| RushHour | 50% | 25%  | 15%        | 10% |
| QuietRoad| 70% | 10%  | 15%        | 5%  |
| Highway  | 35% | 40%  | 5%         | 20% |

### 3. Traffic.Ingestion.Proxy (ASP.NET Core API)

**API gateway** for all inbound telemetry. Validates, rate-limits, and persists via transactional outbox.

| Feature | Detail |
|---------|--------|
| **Route** | `POST /api/v1/telemetry` (authenticated, rate-limited) |
| **Auth** | `X-Api-Key` header validated by `ApiKeyAuthenticationHandler` against `AUTH_API_KEY` env var |
| **Rate limiting** | Fixed window: 100 requests/min per IP, queue of 5 |
| **CORS** | `AllowDashboard` policy for dashboard origins |
| **Swagger** | `/swagger` UI in all environments |
| **Outbox** | Writes `EventEnvelope` JSON to `outbox_messages` table; `OutboxRelayService` polls + publishes to RabbitMQ |
| **Deferral** | Schema Registry unreachable → 15s cooldown, deferred_at+defer_count updated per poll. Incompatible schema → 5 min cooldown, log once on first occurrence |
| **Schema validation** | Before publishing to RabbitMQ, checks `SchemaVersion` vs. Schema Registry; defers incompatible/unreachable messages |
| **Tracing** | OpenTelemetry with `AspNetCoreInstrumentation` + `ConsoleExporter` |
| **Port** | `5000` |

**Endpoints:**
- `POST /api/v1/telemetry` — Submit an `EventEnvelope` (requires API key)
- `GET /health` — Health check (used by Docker HEALTHCHECK)
- `GET /ready` — Readiness check

### 4. Traffic.Analytics.Engine (ASP.NET Core + BackgroundService)

**Idempotent consumer** that processes telemetry from RabbitMQ, validates, deduplicates, and persists to PostgreSQL.

| Feature | Detail |
|---------|--------|
| **Consumption** | Main queue with prefetch=1, 3 retries via 30s TTL retry queue, then DLQ |
| **Idempotency** | `processed_events` table with `ON CONFLICT (idempotency_key) DO NOTHING` |
| **Schema validation** | Checks `SchemaVersion` vs. Schema Registry before processing; rejects incompatible to DLQ |
| **Retry** | 3 attempts; after exhaustion → dead-letter exchange, logged to `poisoned_detections` |
| **Tracing** | OpenTelemetry with `ActivitySource("Traffic.Analytics.Engine")`, reads `traceparent` from message headers for distributed trace propagation |
| **Port** | `5091` (health endpoint only) |

**RabbitMQ topology (declared at startup):**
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

**Read-only web dashboard** for visualizing vehicle detection data.

| Feature | Detail |
|---------|--------|
| **Auth** | Cookie-based; password-only login at `/Auth/Login` (env var `DASHBOARD_PASSWORD`) |
| **Data** | Read-only queries against `VehicleDetections` table |
| **Swagger** | `/swagger` UI |
| **Port** | `8080` |

### 6. Traffic.SchemaRegistry (ASP.NET Core API)

**Lightweight schema registry** for runtime contract validation between producers and consumers.

| Feature | Detail |
|---------|--------|
| **Storage** | `schema_registry` table in PostgreSQL |
| **Seeding** | Registers `VehicleDetection` v1 on startup |
| **Compatibility** | Registered = compatible (simple existence check; can evolve to full forward/backward) |
| **Port** | `5092` |

**Endpoints:**
- `POST /api/v1/schemas` — Register a new schema (name, version, schema_text)
- `GET /api/v1/schemas/{name}/versions/{version}/compatibility` — Check if a version is registered and compatible
- `GET /api/v1/schemas/{name}/versions` — List all versions of a schema
- `GET /health` — Health check
- `GET /ready` — Readiness check

### 7. Traffic.Database.Migrations (Console App)

**DbUp-based schema migration tool** that applies SQL migration scripts to PostgreSQL. Runs as a one-shot container in `docker-compose` before any app service starts, and is also used by test classes to create the schema in Testcontainers-based integration tests.

| Feature | Detail |
|---------|--------|
| **Migration engine** | DbUp v5.0.40 with `dbup-postgresql` |
| **Script source** | Embedded resource from `db/migrations/*.sql` (linked, not copied) |
| **Entry point** | `Program.cs` accepts `--connection-string="..."` |
| **Shared helper** | `DbUpRunner.Run(connectionString)` — used by all 5 integration test classes |
| **Idempotent** | `IF NOT EXISTS` on all DDL; DbUp tracks `schemaversions` journal table |

### 8. Test Projects

| Project | Type | Tests |
|---------|------|-------|
| `tests/Traffic.Core.Tests` | xUnit | 20 tests: envelope creation, protobuf round-trip, topology constants, vehicle type preservation |
| `tests/Traffic.Integration.Tests` | xUnit | 14 integration tests (requires running Docker stack) |
| `tests/Traffic.Analytics.Engine.Tests` | xUnit | 3 black-box integration tests (PostgreSQL, RabbitMQ, WireMock) |

---

## Database Schema (`db/migrations/0001_initial_schema.sql`)

Schema is applied via **DbUp migrations** at container startup (`migrate` service) and in integration test `InitializeAsync()`. All DDL uses `CREATE TABLE IF NOT EXISTS` for idempotency. Single source of truth is `db/migrations/0001_initial_schema.sql`.

```sql
-- VehicleDetections: main analytics table (inserted by Analytics Engine)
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

-- poisoned_detections: DLQ audit log
CREATE TABLE IF NOT EXISTS poisoned_detections (
    id UUID PRIMARY KEY,
    raw_payload TEXT NOT NULL,
    exception_message TEXT NOT NULL,
    quarantined_at TIMESTAMP NOT NULL
);

-- processed_events: idempotency dedup
CREATE TABLE IF NOT EXISTS processed_events (
    idempotency_key UUID PRIMARY KEY,
    event_id VARCHAR(255) NOT NULL,
    event_type VARCHAR(100) NOT NULL,
    producer_id VARCHAR(100) NOT NULL,
    produced_at TIMESTAMP NOT NULL,
    processed_at TIMESTAMP NOT NULL DEFAULT NOW()
);

-- outbox_messages: transactional outbox for at-least-once delivery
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

-- schema_registry: known schema versions for runtime contract validation
CREATE TABLE IF NOT EXISTS schema_registry (
    id SERIAL PRIMARY KEY,
    name VARCHAR(255) NOT NULL,
    version INT NOT NULL,
    schema_text TEXT NOT NULL,
    created_at TIMESTAMP NOT NULL DEFAULT NOW(),
    UNIQUE(name, version)
);
```

---

## Configuration Pattern

All services use `IOptions<T>` POCOs with `ValidateOnStart()` and `IConfiguration` layering (JSON → environment variables). Container env vars use `__` (double underscore) as the section-key separator (e.g., `Database__ConnectionString`).

| Config Section | Used By | Key Properties |
|----------------|---------|----------------|
| `IngestionProxy` | Simulator | `BaseUrl` (default: `http://ingestor:5000`) |
| `Auth` | Simulator, Proxy, Dashboard | `ApiKey` (default: `dev-api-key-change-me`), `DashboardPassword` |
| `RabbitMQ` | Proxy, Engine | `Host` (default: `rabbitmq`), `QueueName` |
| `Database` | Proxy, Engine, Dashboard, SchemaRegistry | `ConnectionString` |
| `IngestionProxy` (section) | Proxy | `BaseUrl` |
| `AnalyticsEngine` | Engine | `HealthPort` (default: `5091`) |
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
  - Installs `curl` for HEALTHCHECK
  - Copies published output
  - Runs as `USER app` (non-root)
  - HEALTHCHECK via curl
```

Base images pinned to SHA256 digests for reproducible builds.

### Docker Compose

Eight services defined in `docker-compose.yml`:

| Service | Port | Depends On | Healthcheck |
|---------|------|-----------|-------------|
| `db` (PostgreSQL) | 5432 | — | `pg_isready` |
| `rabbitmq` (3-management) | 5672, 15672 | — | `rabbitmq-diagnostics check_port_connectivity` |
| `migrate` (DbUp) | — | db (healthy) | — (one-shot, `service_completed_successfully`) |
| `simulator` | — | ingestor, rabbitmq | — |
| `schema-registry` | 5092 | db, migrate (completed) | `curl :5092/health` |
| `ingestor` | 5000 | rabbitmq, schema-registry, migrate (completed) | `curl :5000/health` |
| `analytics-engine` | 5091 | db, rabbitmq, schema-registry, migrate (completed) | `curl :5091/health` |
| `dashboard` | 8080 | analytics-engine, db, migrate (completed) | `curl :8080/health` |

### CI Pipeline (`.github/workflows/ci.yml`)

Triggered on push/PR to `main`/`master`:

1. `actions/checkout@v7`
2. `actions/setup-dotnet@v5` (.NET 9.0.x)
3. `dotnet restore`
4. `dotnet build --no-restore -c Release`
5. `dotnet test tests/Traffic.Core.Tests` (unit tests)
6. **Validate database migration** — starts a PG container, runs `Traffic.Database.Migrations` against it, verifies exit code 0
7. `dotnet test tests/Traffic.Integration.Tests` (14 integration tests — PG, RabbitMQ)
8. `dotnet test tests/Traffic.Analytics.Engine.Tests` (3 engine tests — PG, RabbitMQ, WireMock)
9. `docker compose build` (build all service images)
10. `docker compose -f docker-compose.test.yml up --build --abort-on-container-exit` (e2e test)

---

## Security

| Layer | Mechanism |
|-------|-----------|
| **Ingestion API** | `X-Api-Key` header validated by `ApiKeyAuthenticationHandler` |
| **Dashboard** | Cookie auth, password-only login (no username), SHA256 hashed session cookie |
| **Docker runtime** | `USER app` (non-root) in all service containers |
| **Base images** | SHA256-pinned digests |
| **DB credentials** | Environment variables (`POSTGRES_USER`, `POSTGRES_PASSWORD`) |
| **Secrets** | `.env` file excluded via `.dockerignore` |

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

---

## Key Design Decisions

| Decision | Rationale |
|----------|-----------|
| **Contract-first with protobuf** | `.proto` is the single source of truth; C# codegen is a build artifact; Python and other consumers use `.proto` directly via `protoc` |
| **Transactional outbox** | Prevents dual-write problems: write to DB + publish to queue in one transaction; `OutboxRelayService` polls and publishes reliably |
| **Idempotency via DB** | `processed_events` with `ON CONFLICT DO NOTHING` ensures at-most-once processing without distributed locking |
| **Retry + DLQ** | 3 retries with 30s TTL via RabbitMQ delayed retry queue; after exhaustion, message is dead-lettered and logged to `poisoned_detections` |
| **Schema Registry** | Lightweight PostgreSQL-backed version tracking; proxy validates on publish, engine validates on consume; registered = compatible for v1 |
| **Outbox deferral** | Messages deferred due to Unreachable registry get 15s per-row cooldown; Incompatible gets 5 min cooldown. `defer_count`/`deferred_at`/`defer_reason` columns track state on each row. The registry client's in-memory 15s cooldown and the SQL WHERE filter work together to avoid hammering either the registry or the database |
| **Producer interchangeability** | Any producer (Simulator, YOLO inference, Raspberry Pi) emits identical `VehicleDetection` proto; the platform is producer-agnostic |
| **Simulator scenarios** | Weighted random distributions with different vehicle mixes, confidence ranges, and bounding boxes per scenario; chaos injection every 5th message |
| **Build once, deploy many** | Single `Dockerfile` with `ARG PROJECT_PATH` + `IConfiguration`/`IOptions<T>` env-var override |
| **Fail-fast configuration** | `ValidateOnStart()` + explicit null checks on connection strings prevent silent misconfiguration |
| **Graceful shutdown** | `CancellationToken` in `BackgroundService.ExecuteAsync`, `try/finally` for cleanup logging |
| **Cross-camera detections** | Detections are per-camera sighting events, not deduplicated across cameras. A vehicle passing multiple tripwires produces multiple rows. Cross-camera vehicle re-identification (matching sightings to a single physical vehicle) is out of scope — it requires visual re-identification, not just timestamp/proximity heuristics, to do correctly, and was deliberately excluded to keep the platform's scope on ingestion/processing architecture rather than computer vision. |

---

## Directory Structure

```
TrafficAnalyticsSystem/
├── .github/workflows/ci.yml          # CI pipeline
├── .dockerignore                     # Docker build exclusions
├── .env                              # Local env vars (gitignored)
├── Dockerfile                        # Shared multi-stage build
├── Dockerfile.test                   # CI test runner image
├── ProjectStructure.md               # This file
├── docker-compose.yml                # Full stack
├── docker-compose.test.yml           # CI integration test
├── db/
│   └── migrations/
│       └── 0001_initial_schema.sql   # DbUp migration (single source of truth)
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
│   └── appsettings.Simulator.json
├── Traffic.Ingestion.Proxy/          # API gateway
│   ├── Services/
│   │   ├── OutboxRelayService.cs
│   │   ├── OutboxWriter.cs
│   │   ├── RabbitMqTelemetryPublisher.cs
│   │   └── ApiKeyAuthenticationHandler.cs
│   ├── Configuration/
│   │   └── IngestionProxyOptions.cs
│   └── Program.cs
├── Traffic.Analytics.Engine/         # Stream processor
│   ├── Services/
│   │   └── TelemetryConsumerService.cs
│   ├── Configuration/
│   │   └── AnalyticsEngineOptions.cs
│   └── Program.cs
├── Traffic.Dashboard/                # Web UI
│   ├── Controllers/
│   │   └── AuthController.cs
│   ├── Configuration/
│   │   └── DashboardOptions.cs
│   └── Program.cs
├── Traffic.SchemaRegistry/           # Schema registry
│   ├── Services/SchemaRepository.cs
│   ├── Configuration/SchemaRegistryOptions.cs
│   ├── Models/SchemaEntry.cs
│   └── Program.cs
└── tests/
    ├── Traffic.Core.Tests/           # 20 unit tests
    ├── Traffic.Integration.Tests/    # 14 integration tests
    └── Traffic.Analytics.Engine.Tests/ # 3 black-box tests
```
