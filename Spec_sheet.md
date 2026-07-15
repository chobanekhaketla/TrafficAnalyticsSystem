# Spec Sheet: Flutter Mobile Client for TrafficAnalyticsSystem

## Goal

Build a Flutter boilerplate app that runs vehicle detection **on-device** using Google
ML Kit (no inference happens server-side — the phone does the detection, then reports
structured results to the existing backend), and reports detections to
`Traffic.Ingestion.Proxy` using the exact same wire contract the Simulator already
uses. Done correctly, this app is just another `ProducerId` in the system — no backend
changes are required to accept it.

This is a **boilerplate**: camera capture, inference wiring, and the networking
contract are fully specified below. The actual trained detection model is not — see
"ML Kit Model Requirements" for why, and what to do about it.

---

## 1. System Contract Reference (read this first — this is the part that must be exact)

Every bug this session that broke the pipeline for hours was a contract mismatch
(wrong field name, wrong seeded schema string, wrong config precedence) — not a hard
technical problem. Get this section right and the app will work the first time.

### 1.1 HTTP endpoint

```
POST /api/v1/telemetry
Host: <ingestor-base-url>   (see "Reaching the Backend" below — not exposed by default)
Content-Type: application/json
X-Api-Key: <shared secret>   (docker-compose: Auth__ApiKey, default "dev-api-key-change-me")
```

Response codes:
- `202 Accepted` — normal success.
- `429 Too Many Requests` with `{"accepted": true, ...}` in the body — you were
  rate-limited (100 req/min per source IP), but the server still durably queued it via
  its transactional outbox. Treat this as a soft success, not a failure, as long as
  `accepted` is `true`. If `accepted` is absent/false, back off and retry.
- `400 Bad Request` — malformed envelope (missing `idempotencyKey` or empty `payload`).
- `401 Unauthorized` — wrong/missing `X-Api-Key`.

### 1.2 Envelope JSON shape (`EventEnvelope`)

All fields are **camelCase** in JSON. Every field below is required unless noted.

```json
{
  "eventType": "VehicleDetected.v1",
  "eventId": "<string, unique per detection>",
  "idempotencyKey": "<GUID string, unique per delivery attempt>",
  "producerId": "<string, unique per app install — see 1.4>",
  "correlationId": "<GUID string>",
  "schemaVersion": 1,
  "occurredAt": "<ISO-8601 UTC timestamp, e.g. 2026-07-15T15:27:38.016336Z>",
  "payload": "<base64-encoded VehicleDetection protobuf bytes>",
  "contentType": "application/x-protobuf"
}
```

**`eventType` must be exactly `"VehicleDetected.v1"`, case-sensitive, no variations.**
This is not a display label — it's checked against a registered schema name on both the
Ingestion Proxy and the Analytics Engine. A single-character mismatch here (this
happened for real, mid-session, on the server side) means every detection is silently
and permanently rejected as "incompatible" with no data ever reaching the database. If
you ever see events accepted (`202`) but never showing up on the Dashboard, this is the
first thing to check.

`schemaVersion` must be `1` (matches `VersionInfo.CurrentSchemaVersion` server-side).

`contentType` must be `"application/x-protobuf"` — the payload is real protobuf bytes,
not JSON, even though it's transported inside a base64 string in a JSON envelope.

### 1.3 Payload shape (`VehicleDetection` protobuf)

This is the actual wire contract, copied verbatim from
`Traffic.Core/Protos/contracts.proto` — copy this exact file into the Flutter project
rather than retyping field numbers by hand (see §3.2):

```protobuf
syntax = "proto3";
package traffic.core.v1;
import "google/protobuf/timestamp.proto";

message BoundingBox {
  int32 x = 1;
  int32 y = 2;
  int32 width = 3;
  int32 height = 4;
}

enum VehicleType {
  VEHICLE_TYPE_UNSPECIFIED = 0;
  VEHICLE_TYPE_CAR = 1;
  VEHICLE_TYPE_TRUCK = 2;
  VEHICLE_TYPE_MOTORCYCLE = 3;
  VEHICLE_TYPE_BUS = 4;
}

message VehicleDetection {
  string event_id = 1;
  string camera_id = 2;
  google.protobuf.Timestamp timestamp = 3;
  VehicleType vehicle_type = 4;
  double confidence = 5;
  BoundingBox bounding_box = 6;
  string tripwire_id = 7;
  reserved 8 to 15;
}
```

Required fields, enforced server-side (missing either → permanently rejected, straight
to the dead-letter queue, no retry): `camera_id`, `event_id`. Keep both non-empty.

### 1.4 Identity fields — what this app should actually send

| Field | What to send | Why |
|-------|---------------|-----|
| `producerId` | A stable identifier unique to this app install, e.g. `"flutter-mobile-<installation-uuid>"`. Generate once on first launch, persist locally (`shared_preferences`), reuse forever. **Never** send `"simulator"` — that's the Simulator's identity and mixing in would make its data unverifiable | Every `VehicleDetections` row is tagged with `ProducerId`. The Dashboard's "Detections by Source" card and any `GROUP BY ProducerId` query use this to distinguish your app's real data from simulator/test data — this is the entire mechanism for verifying "is my new source working" |
| `camera_id` (inside the protobuf payload) | A human-meaningful, stable identifier for this device's mounting position, e.g. `"PHONE-<location-code>"` — configurable in-app, not hardcoded | Used for busiest-camera stats and per-camera indexing; should reflect physical deployment, not the software producing it (that's `producerId`'s job) |
| `tripwire_id` | Optional; if the app doesn't do lane/tripwire logic, send an empty string or omit — it's nullable server-side | — |
| `eventId` | New unique value per detection (a UUID is fine) | Used for display/lookup; not the dedup key |
| `idempotencyKey` | New unique GUID **per delivery attempt** (not per detection, if you implement client-side retry — see §5) | Server-side `ON CONFLICT (idempotency_key) DO NOTHING` dedup |

### 1.5 Reaching the backend

By default in `docker-compose.yml`, `ingestor` (the service this app talks to) is
**not exposed to the host** — only `dashboard` (`:8080`), `db` (`:5432`), and
`rabbitmq` (`:5672`/`:15672`) are. To let a phone on the same network reach it:

- **Local testing (same LAN)**: add a `ports: ["5000:5000"]` mapping to the `ingestor`
  service in `docker-compose.yml`, then point the app at
  `http://<host-machine-LAN-IP>:5000`.
- **Real deployment**: put a reverse proxy (nginx, Caddy, a cloud load balancer) in
  front of `ingestor` with TLS, and point the app at that public HTTPS URL instead.
  Never ship a phone app pointed at a bare HTTP endpoint with a hardcoded shared API
  key for production use — see §6, "Known Limitations."

---

## 2. ML Kit Model Requirements — read before wiring up inference

Google ML Kit's **base Object Detection & Tracking API**
(`google_mlkit_object_detection` with no custom model) only classifies into 5 coarse
categories (`Fashion good`, `Food good`, `Home good`, `Place`, `Plant`) — it does
**not** distinguish car/truck/motorcycle/bus, and its localization-only mode gives
bounding boxes with no vehicle-specific label at all.

To populate `VehicleType` correctly, this app needs a **custom TFLite object-detection
model** (trained on classes matching `VEHICLE_TYPE_CAR` / `_TRUCK` / `_MOTORCYCLE` /
`_BUS`) loaded via ML Kit's custom-model support
(`LocalModel`/`CustomObjectDetectorOptions` in `google_mlkit_object_detection`). This
is standard — e.g. a MobileNet-SSD or YOLO-tiny model fine-tuned on a vehicle subset of
COCO or Open Images, converted to `.tflite`, bundled as a Flutter asset.

**Sourcing/training that model is out of scope for this boilerplate.** For the
boilerplate to run and produce real traffic on the pipeline immediately, wire up
`InferenceService` (§3.4) against a placeholder/stub model or a small pretrained
vehicle-detection `.tflite` file, with a single well-isolated seam
(`InferenceService.detectVehicles(CameraImage)`) so swapping in a properly trained
model later is a one-file change, not a rewrite.

---

## 3. Project Setup

### 3.1 `pubspec.yaml` dependencies

Versions below were current on pub.dev as of 2026-07 — re-check with
`flutter pub add <package>` at implementation time rather than trusting these pins
indefinitely, since Flutter packages move fast:

```yaml
dependencies:
  flutter:
    sdk: flutter
  camera: ^0.12.0                        # camera stream access
  google_mlkit_object_detection: ^0.16.0 # on-device inference, supports custom TFLite models
  protobuf: ^6.0.0                       # runtime support for generated .proto classes
  http: ^1.6.0                           # REST calls to the ingestion endpoint
  uuid: ^4.6.0                           # eventId / idempotencyKey / correlationId generation
  shared_preferences: ^2.5.5             # persist producerId, cameraId, API key, base URL
  connectivity_plus: ^7.3.0              # detect offline state for local retry queue (§5)

dev_dependencies:
  protoc_plugin: ^25.0.0                 # generates lib/generated/*.pb.dart from contracts.proto
                                          # (requires protobuf ^6.0.0 at runtime, matched above)
```

### 3.2 Protobuf codegen — do not hand-write the binary encoding

Copy the real contract file rather than retyping it:

```
cp <repo>/Traffic.Core/Protos/contracts.proto <flutter-app>/protos/contracts.proto
```

Install `protoc` (the C++ protobuf compiler) and the Dart plugin, then generate:

```bash
dart pub global activate protoc_plugin
protoc --dart_out=lib/generated -I protos protos/contracts.proto
```

This produces `lib/generated/contracts.pb.dart` with `VehicleDetection`, `BoundingBox`,
and `VehicleType` Dart classes whose `.writeToBuffer()` output is byte-for-byte
compatible with what `Traffic.Analytics.Engine`'s C# `VehicleDetection.Parser.ParseFrom(...)`
expects. Re-run this step any time `contracts.proto` changes upstream.

### 3.3 Suggested file structure

```
lib/
├── main.dart                       # app entry, camera preview screen
├── generated/
│   └── contracts.pb.dart           # protoc-generated, do not hand-edit
├── config/
│   └── app_config.dart             # base URL, API key, producerId, cameraId (persisted)
├── models/
│   └── event_envelope.dart         # EventEnvelope Dart class + toJson()
├── services/
│   ├── camera_service.dart         # camera stream lifecycle (camera package)
│   ├── inference_service.dart      # ML Kit wrapper: CameraImage -> List<VehicleDetection>
│   ├── telemetry_client.dart       # builds envelope, POSTs, handles 202/429/4xx
│   └── outbox_queue.dart           # optional local retry buffer, see §5
└── ui/
    ├── camera_preview_screen.dart  # live preview + bounding box overlay
    └── settings_screen.dart        # edit base URL / API key / cameraId
```

### 3.4 `InferenceService` — the seam between ML Kit and the wire contract

```dart
class InferenceService {
  final ObjectDetector _detector; // configured with a custom TFLite model, see §2

  Future<List<VehicleDetection>> detectVehicles(
    InputImage image, {
    required String cameraId,
  }) async {
    final objects = await _detector.processImage(image);
    final now = Timestamp.fromDateTime(DateTime.now().toUtc());

    return objects
        .where((o) => o.labels.isNotEmpty && o.labels.first.confidence >= 0.5)
        .map((o) {
      final box = o.boundingBox; // ML Kit gives pixel-space Rect
      return VehicleDetection()
        ..eventId = const Uuid().v4()
        ..cameraId = cameraId
        ..timestamp = now
        ..vehicleType = _mapLabelToVehicleType(o.labels.first.text)
        ..confidence = o.labels.first.confidence
        ..boundingBox = (BoundingBox()
          ..x = box.left.round()
          ..y = box.top.round()
          ..width = box.width.round()
          ..height = box.height.round())
        ..tripwireId = '';
    }).toList();
  }

  VehicleType _mapLabelToVehicleType(String label) {
    switch (label.toLowerCase()) {
      case 'car': return VehicleType.VEHICLE_TYPE_CAR;
      case 'truck': return VehicleType.VEHICLE_TYPE_TRUCK;
      case 'motorcycle': return VehicleType.VEHICLE_TYPE_MOTORCYCLE;
      case 'bus': return VehicleType.VEHICLE_TYPE_BUS;
      default: return VehicleType.VEHICLE_TYPE_UNSPECIFIED;
    }
  }
}
```

Throttle how often this runs against the camera stream (e.g. every 4th–8th frame, or
on a fixed timer like every 500ms) — running full inference on every frame at native
camera FPS will overheat the device and drain the battery quickly for no benefit, since
the backend doesn't need frame-rate-precision timestamps.

### 3.5 `TelemetryClient` — building and sending the envelope

```dart
class TelemetryClient {
  final String baseUrl;
  final String apiKey;
  final String producerId;

  Future<bool> sendDetection(VehicleDetection detection) async {
    final envelope = {
      'eventType': 'VehicleDetected.v1',       // exact string — see §1.2
      'eventId': detection.eventId,
      'idempotencyKey': const Uuid().v4(),
      'producerId': producerId,                 // see §1.4 — never "simulator"
      'correlationId': const Uuid().v4(),
      'schemaVersion': 1,
      'occurredAt': DateTime.now().toUtc().toIso8601String(),
      'payload': base64Encode(detection.writeToBuffer()),
      'contentType': 'application/x-protobuf',
    };

    final response = await http.post(
      Uri.parse('$baseUrl/api/v1/telemetry'),
      headers: {
        'Content-Type': 'application/json',
        'X-Api-Key': apiKey,                    // header name is exactly "X-Api-Key"
      },
      body: jsonEncode(envelope),
    );

    if (response.statusCode == 202) return true;
    if (response.statusCode == 429) {
      final body = jsonDecode(response.body);
      return body['accepted'] == true; // soft success — server queued it anyway
    }
    return false; // 400/401/5xx — caller decides whether to retry
  }
}
```

---

## 4. Configuration

Persist these via `shared_preferences`, editable from a simple settings screen — do not
hardcode them, since every deployment (dev laptop LAN, staging, production) needs
different values:

| Setting | Example | Notes |
|---------|---------|-------|
| Base URL | `http://192.168.1.50:5000` | See §1.5 — `ingestor` isn't exposed by default |
| API key | `dev-api-key-change-me` | Matches `Auth__ApiKey` on the server; change both together |
| Producer ID | `flutter-mobile-<uuid>` | Generate once on first launch, persist forever |
| Camera ID | `PHONE-FRONT-DOOR` | Set per physical deployment |

---

## 5. Offline Resilience (recommended, not required for boilerplate)

Real phones lose network. A minimal local outbox mirrors the server-side pattern
already used by `Traffic.Ingestion.Proxy`: on send failure, write the envelope to a
local SQLite/Hive queue instead of dropping it, and retry with backoff when
`connectivity_plus` reports the network is back. Cap local retries (e.g. 5, matching
the server's `OutboxRelayService.MaxRetryCount`) so a permanently-broken entry doesn't
sit in the local queue forever either — the exact same lesson learned server-side this
session applies here.

---

## 6. Known Limitations / Next Steps

- **No per-device authentication.** The backend currently uses one shared `X-Api-Key`
  for every producer (simulator, this app, anything else). Anyone with the key can post
  as any `producerId` they choose. Fine for local dev/testing; before any real
  deployment, this needs per-device credentials issued server-side — flagged, not
  built, in this session's backend work.
- **No trained vehicle-detection model included** — see §2. The boilerplate's
  `InferenceService` seam is ready for one; sourcing/training it is separate work.
- **Rate limiting is per-IP, not per-device.** Multiple phones behind the same NAT/WiFi
  will share the Ingestion Proxy's 100 req/min budget. Throttle detection frequency
  client-side (§3.4) accordingly if deploying more than a couple of devices on one
  network.
- **`eventType` and `schemaVersion` are load-bearing strings/numbers, not
  cosmetic.** If a future server-side schema version bump happens, this app's
  `schemaVersion` and the registered Schema Registry entry must be updated together —
  see §1.2's callout for exactly why a mismatch here is silent and total, not a loud
  error.
