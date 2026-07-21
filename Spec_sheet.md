# Spec Sheet: Flutter Mobile Client for TrafficAnalyticsSystem

## Goal

Build a Flutter boilerplate app that runs vehicle detection **on-device** using a
YOLOv8n TFLite model via the `ultralytics_yolo` package (no inference happens
server-side — the phone does the detection, then reports structured results to the
existing backend), and reports detections to `Traffic.Ingestion.Proxy` — specifically,
`POST /api/v1/telemetry` on that service, see §1.1/§1.5 — using the exact same wire
contract the Simulator already uses. Done correctly, this app is just another
`ProducerId` in the system — no backend changes are required to accept it.

This is a **manual-capture** app, not a continuous-monitoring one: the user watches
the live camera preview themselves, and taps a capture button when they see a
vehicle — like taking a photo, except instead of saving an image, that single frame
runs through on-device inference and each detection in the result is sent as one
event. This matters for how the wire contract is used: a manual tap is already one
discrete sighting by construction, matching how the backend's data model treats one
`VehicleDetections` row as one discrete sighting event (the Simulator behaves the
same way — one event per simulated sighting, not a continuous stream).

This is a **boilerplate**: camera capture, the manual capture flow, inference wiring,
and the networking contract are fully specified below.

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
X-Api-Key: <shared secret>   (docker-compose: Auth__ApiKey, from AUTH_API_KEY in .env — required, no default)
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

In `docker-compose.yml`, `ingestor` (`:5000`) and `dashboard` (`:8080`) are exposed
to the network; `db` (localhost-only `:15432`) and `rabbitmq` (localhost-only
`:5673` AMQP / `:15673` management) are reachable only from the host machine.

- **Local testing (same LAN)**: point the app at `http://<host-machine-LAN-IP>:5000`.
- **Real deployment**: put a reverse proxy (nginx, Caddy, a cloud load balancer) in
  front of `ingestor` and `dashboard` with TLS, and point clients at that public
  HTTPS URL instead. **Everything in the compose stack speaks plain HTTP** — the
  API key, dashboard password, and auth cookie all travel unencrypted, so TLS
  termination is a hard requirement before exposing any port beyond a trusted
  network. The dashboard's auth cookie is marked Secure automatically when served
  over HTTPS. Never ship a phone app pointed at a bare HTTP endpoint with a
  hardcoded shared API key for production use — see §6, "Known Limitations."

---

## 2. On-device inference: YOLOv8n via `ultralytics_yolo`

This app runs `yolov8n.tflite` through the official **`ultralytics_yolo`** Flutter
plugin (published by Ultralytics themselves — verified publisher on pub.dev, actively
maintained), not a raw TFLite interpreter and not Google ML Kit.

Two reasons this is the right choice over the alternatives:

- **vs. raw `tflite_flutter`**: YOLO's exported output is a dense grid of anchor
  predictions (for the standard 80-class export at 640×640: a `[1, 84, 8400]` tensor —
  4 box coords + 80 class scores per anchor) that needs manual preprocessing, decode,
  and non-max suppression (NMS) to turn into actual detections. `ultralytics_yolo`
  does all of that internally — preprocessing, decode, NMS, and quantization scaling
  for `int8` models — so this boilerplate doesn't need to hand-roll any of it.
- **vs. Google ML Kit's custom-model support** (`CustomObjectDetectorOptions`): ML
  Kit's wrapper assumes a single-shot-detector output shape — "here are N regions,
  each already labeled" — which doesn't match YOLO's dense-grid output at all, so it
  fights the model instead of helping.

### 2.1 What the package gives you

`ultralytics_yolo` loads a custom bundled `.tflite` asset directly (no cloud
model-download step needed). This boilerplate uses its **`YOLO`** class — single-image
inference: call it against one captured photo, get back a list of detections (class,
confidence, bounding box) already decoded and NMS'd internally. Since this app runs
inference only on a manually-captured frame (§3.4), not a continuous camera stream,
`YOLO` is the whole API surface needed — there's no ongoing capture loop for a
streaming-oriented API to own.

This is the verified API surface, confirmed against the pinned `0.6.10` package
source (`lib/yolo.dart`, `lib/models/yolo_result.dart`):

```dart
final yolo = YOLO(modelPath: 'assets/yolov8n.tflite', task: YOLOTask.detect);
await yolo.loadModel();

final imageBytes = await capturedImage.readAsBytes(); // capturedImage: File
final rawResult = await yolo.predict(imageBytes); // Future<Map<String, dynamic>>, NOT a List

final detections = (rawResult['detections'] as List)
    .map((d) => YOLOResult.fromMap(d as Map))
    .toList();
```

`predict()` will auto-call `loadModel()` if it hasn't run yet, but explicit loading
first remains the documented pattern. Two things worth calling out because they're
easy to get wrong by guessing from the constructor alone:

- **`predict()` takes `Uint8List` bytes, not a `File`.** Convert with
  `File.readAsBytes()` first.
- **`predict()` returns a `Map<String, dynamic>`, not a list of results directly.**
  The actual detections live under the `'detections'` key as a `List` of raw maps,
  each of which decodes via `YOLOResult.fromMap()` into a typed `YOLOResult`.

`YOLOResult`'s real fields (from `lib/models/yolo_result.dart`): `className` (String,
e.g. `"car"`), `confidence` (double), `boundingBox` (a `dart:ui Rect` in pixel
coordinates — use `.left`, `.top`, `.width`, `.height`), plus a `normalizedBox` Rect
(0.0–1.0 range) and task-specific fields (`mask`, `keypoints`, `angle`, etc.) not
relevant to plain object detection.

### 2.2 Class mapping: model output → `VehicleType`

Whatever class labels the model reports (COCO string labels like `"car"`, or numeric
indices if metadata isn't embedded), you still need to map them onto this backend's
`VehicleType` enum — see §3.4 for the mapping table and its caveat about custom-trained
class sets.

### 2.3 Model quality note

`yolov8n` (nano) is the smallest/fastest variant in the YOLOv8 family, tuned for
on-device/edge use — reasonable choice for a phone. Stock COCO-trained weights give
you general car/truck/bus/motorcycle detection out of the box; if precision on your
specific camera angles/lighting/vehicle mix matters, fine-tuning on your own footage
will do more for accuracy than switching model architecture. That's separate work
from this boilerplate.

If `ultralytics_yolo` ever doesn't fit — a task it doesn't support, a codec issue on a
specific device — raw `tflite_flutter` is the fallback, at the cost of hand-rolling
the preprocess/decode/NMS pipeline yourself.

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
  ultralytics_yolo: ^0.6.10              # YOLOv8 inference: preprocess/decode/NMS handled internally
  protobuf: ^6.0.0                       # runtime support for generated .proto classes
  http: ^1.6.0                           # REST calls to the ingestion endpoint
  uuid: ^4.6.0                           # eventId / idempotencyKey / correlationId generation
  shared_preferences: ^2.5.5             # persist producerId, cameraId, API key, base URL
  connectivity_plus: ^7.3.0              # detect offline state for local retry queue (§5)

dev_dependencies:
  protoc_plugin: ^25.0.0                 # generates lib/generated/*.pb.dart from contracts.proto
                                          # (requires protobuf ^6.0.0 at runtime, matched above)
```

Place `yolov8n.tflite` under `assets/` and register it in `pubspec.yaml`'s `flutter:
assets:` section — `ultralytics_yolo` loads it via a local asset path (§2.1), not a
network fetch, so it ships inside the app bundle.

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
│   ├── camera_service.dart         # camera preview lifecycle (camera package)
│   ├── inference_service.dart      # ultralytics_yolo wrapper: File -> List<VehicleDetection>
│   ├── telemetry_client.dart       # builds envelope, POSTs, handles 202/429/4xx
│   └── outbox_queue.dart           # optional local retry buffer, see §5
└── ui/
    ├── camera_preview_screen.dart  # live preview + shutter-style capture button; on tap,
    │                                # captures a frame and hands it to InferenceService.
    │                                # Bounding-box results rendered via a CustomPainter,
    │                                # kept decoupled from detection logic (display only)
    └── settings_screen.dart        # edit base URL / API key / cameraId
```

### 3.4 `InferenceService` — the seam between YOLOv8n and the wire contract

This runs once per manual capture (§3.3's camera preview screen calls this after the
user taps the shutter button), not on a continuous stream — so there's no throttling
or frame-skipping logic needed here at all.

Everything below is real, working code. `predict()`'s call signature and the
`YOLOResult` field names are both confirmed against the pinned `0.6.10`
`ultralytics_yolo` package source (`lib/yolo.dart`, `lib/models/yolo_result.dart`) —
see §2.1 for the two corrections that came out of that check (bytes, not `File`; a
`Map` wrapper, not a bare list).

```dart
class InferenceService {
  late final YOLO _yolo;

  static const double confThreshold = 0.5;

  // Standard COCO class labels for vehicle classes. Replace this map entirely if you
  // fine-tuned on a custom class set instead of stock COCO weights.
  static const Map<String, VehicleType> _classMap = {
    'car': VehicleType.VEHICLE_TYPE_CAR,
    'motorcycle': VehicleType.VEHICLE_TYPE_MOTORCYCLE,
    'bus': VehicleType.VEHICLE_TYPE_BUS,
    'truck': VehicleType.VEHICLE_TYPE_TRUCK,
  };

  Future<void> loadModel() async {
    _yolo = YOLO(modelPath: 'assets/yolov8n.tflite', task: YOLOTask.detect);
    await _yolo.loadModel();
  }

  Future<List<VehicleDetection>> detectVehicles(
    File capturedImage, {
    required String cameraId,
  }) async {
    final imageBytes = await capturedImage.readAsBytes();
    final rawResult = await _yolo.predict(imageBytes); // Map<String, dynamic>, see §2.1
    final detections = (rawResult['detections'] as List? ?? const [])
        .map((d) => YOLOResult.fromMap(d as Map))
        .toList();
    final now = Timestamp.fromDateTime(DateTime.now().toUtc());

    return detections
        .where((r) =>
            r.confidence >= confThreshold && _classMap.containsKey(r.className))
        .map((r) => VehicleDetection()
          ..eventId = const Uuid().v4()
          ..cameraId = cameraId
          ..timestamp = now
          ..vehicleType = _classMap[r.className]!
          ..confidence = r.confidence
          ..boundingBox = (BoundingBox()
            ..x = r.boundingBox.left.round()
            ..y = r.boundingBox.top.round()
            ..width = r.boundingBox.width.round()
            ..height = r.boundingBox.height.round())
          ..tripwireId = '')
        .toList();
  }
}
```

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
| API key | `<value of AUTH_API_KEY in .env>` | Matches `Auth__ApiKey` on the server; change both together |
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
- **§2.1/§3.4's `ultralytics_yolo` integration was re-verified against the pinned
  `0.6.10` package source** (previously flagged as unverified in this doc). Two
  corrections came out of that check: `predict()` takes `Uint8List` bytes, not a
  `File`, and returns a `Map<String, dynamic>` (detections live under the
  `'detections'` key), not a bare list. `YOLOResult`'s real fields are `className`,
  `confidence`, and a `boundingBox`/`normalizedBox` pair of `dart:ui Rect`s. If the
  package is ever upgraded past `0.6.10`, re-check this against the new version's
  source before assuming it still holds.
- **The COCO class-label map (§3.4) assumes stock, untuned YOLOv8n weights.** If you
  fine-tuned on a custom dataset/class set, `_classMap` needs to match your training
  config's class labels, not COCO's.
- **Rate limiting is per-IP, not per-device.** Multiple phones behind the same NAT/WiFi
  will share the Ingestion Proxy's 100 req/min budget. Unlikely to matter for a
  manual-capture app (inference only runs per tap, not continuously), but worth
  knowing if you deploy several devices on one network and someone starts capturing
  in a tight loop.
- **This boilerplate is manual-capture only.** If a future version adds
  automated/continuous monitoring (inference running against a live camera stream
  instead of on tap), that reintroduces the "same vehicle detected across many
  frames" problem this design currently avoids by construction — an object-tracking
  layer (e.g. IoU-based, matching detections across frames and emitting one event per
  completed track) would become necessary again at that point. Out of scope here.
- **`eventType` and `schemaVersion` are load-bearing strings/numbers, not
  cosmetic.** If a future server-side schema version bump happens, this app's
  `schemaVersion` and the registered Schema Registry entry must be updated together —
  see §1.2's callout for exactly why a mismatch here is silent and total, not a loud
  error.
