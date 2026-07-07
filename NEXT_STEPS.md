# Next Steps — Traffic Analytics Platform

## Legend

| Icon | Meaning |
|------|---------|
| ✅ | Done |
| ⬜ | Not started |
| 🔴 | Critical |
| 🟡 | Should-Fix |
| 🟢 | Nice-to-Have |

---

# Remaining Work (Priority-Ordered)

---

## 1. 🟢 Nice-to-Have — Observability: distributed tracing

OpenTelemetry packages are installed in the Proxy and Dashboard but are only wired up in the Dashboard (for ASP.NET Core instrumentation). The Proxy's `OpenTelemetry.Instrumentation.Http` package is installed but never configured.

**What to do:**
- Wire up `AddOpenTelemetry().WithTracing(...)` in the Proxy with `AddAspNetCoreInstrumentation()` + `AddConsoleExporter()` (mirror the Dashboard pattern)
- Add `AddSource("Traffic.Analytics.Engine")` to the Engine's OTel setup and emit activity spans around envelope processing
- Propagate trace context via RabbitMQ headers (`Activity.Current?.Id` in message properties)
- This gives end-to-end trace visibility: HTTP POST → outbox → RabbitMQ → analytics engine → DB insert

---

## 2. 🟢 Nice-to-Have — Refactor Simulator into deterministic contractual producer

The simulator is functional but has remaining quality gaps:

- `new Random()` with seed from config (done) but no named scenario methods (`GenerateRushHour()`, `GenerateQuietRoad()`, `GenerateHighway()`)
- No named scenario methods — extract as generators returning `VehicleDetection`

**What to do:**
- Extract scenario generators as named methods returning `VehicleDetection`

---

## 3. 🟢 Nice-to-Have — Schema registry integration

Today there is no runtime check that a producer and consumer agree on schema version. A message serialized with `VehicleDetection` v1 but consumed by an engine expecting v2 would silently deserialize incorrectly.

**What to do:**
- Evaluate Confluent Schema Registry or Apicurio (either runs in Docker)
- On publish: the proxy (or producer) checks that the payload's schema version is compatible with the registered schema
- On consume: the analytics engine validates the envelope's `SchemaVersion` against the expected version before parsing
- The `SchemaVersion` field already exists on `EventEnvelope` — it just needs to be enforced

---

## 4. 🟢 Nice-to-Have — Traffic.Inference.Service (Python + YOLO)

A new service running a YOLO ONNX model that captures camera frames, performs inference, and POSTs `VehicleDetection` events to the ingestion proxy.

**Architecture constraints:**
- Must reference `Traffic.Core` (or the `.proto` directly via `stubs/python/contracts_pb2.py`)
- Must POST to the ingestion proxy — no direct queue access
- Zero knowledge of RabbitMQ, PostgreSQL, or the analytics pipeline
- Follow Clean Architecture: `InferenceService` → `ICameraCapture` / `IObjectDetector` → `ITelemetryIngestion`

---

## 5. 🟢 Nice-to-Have — Helm charts

Kubernetes manifests or Helm charts for every service.

**What to do:**
- One Helm chart per service, or a single umbrella chart
- Demonstrate ConfigMap (for `appsettings.Production.json`), Secret (for passwords), Deployment with health checks, Service, and HorizontalPodAutoscaler
- Demonstrate "build once, deploy many" via the same Docker image across environments

---

## 6. 🟢 Nice-to-Have — Python producer demo

A minimal Python CLI that generates `VehicleDetection` events via the same `.proto`, using `stubs/python/contracts_pb2.py`, and POSTs to the ingestion proxy.

Demonstrates producer interchangeability in practice. Requires zero changes to the rest of the platform.

---

## Architectural Principles (Reference)

### Contract-First

`Traffic.Core` is the **single source of truth** for all shared contracts. The `.proto` file (`Traffic.Core/Protos/contracts.proto`) is the authoritative schema; C# code generation is a build artifact. Python and future consumers use the `.proto` directly via `protoc`-generated stubs.

### Producer Interchangeability

Every producer (Simulator, Inference.Service, Raspberry Pi, Jetson Nano) emits the exact same `VehicleDetection` proto. The rest of the platform requires zero modification when a new producer type is added.

### Event-Driven Architecture

```
Producer → HTTP POST → Ingestion.Proxy (outbox) → RabbitMQ → Analytics.Engine (idempotent consumer) → PostgreSQL → Dashboard (read-only)
```

### Build Once, Deploy Many

A single Dockerfile with `ARG PROJECT_PATH` produces images for all services. Configuration (via `IConfiguration` + `IOptions<T>`) determines environment-specific behavior without recompilation.
