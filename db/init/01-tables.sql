-- VehicleDetections: per-camera detection events (inserted by Analytics Engine)
-- Partitioning strategy (future): range-partition by month on Timestamp
CREATE TABLE IF NOT EXISTS VehicleDetections (
    id BIGSERIAL PRIMARY KEY,
    EventId VARCHAR(255),
    CameraId VARCHAR(255) NOT NULL,
    Timestamp TIMESTAMP NOT NULL,
    VehicleType VARCHAR(50) NOT NULL,
    Confidence DOUBLE PRECISION NOT NULL,
    TripwireId VARCHAR(255),
    BboxX INTEGER,
    BboxY INTEGER,
    BboxWidth INTEGER,
    BboxHeight INTEGER
);

CREATE INDEX IF NOT EXISTS idx_vehicle_detections_camera_timestamp ON VehicleDetections (CameraId, Timestamp);

-- poisoned_detections: DLQ audit log
CREATE TABLE IF NOT EXISTS poisoned_detections (
    id UUID PRIMARY KEY,
    raw_payload TEXT NOT NULL,
    exception_message TEXT NOT NULL,
    quarantined_at TIMESTAMP NOT NULL
);

-- processed_events: idempotency dedup table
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
