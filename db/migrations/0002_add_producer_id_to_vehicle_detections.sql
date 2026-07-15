-- Tag each detection with the source that produced it (e.g. "simulator",
-- future phone app / Raspberry Pi clients), so new sources can be verified
-- and distinguished without needing to reset or wipe existing data.
ALTER TABLE VehicleDetections ADD COLUMN IF NOT EXISTS ProducerId VARCHAR(100) NOT NULL DEFAULT 'unknown';

CREATE INDEX IF NOT EXISTS idx_vehicle_detections_producer_id ON VehicleDetections (ProducerId);
