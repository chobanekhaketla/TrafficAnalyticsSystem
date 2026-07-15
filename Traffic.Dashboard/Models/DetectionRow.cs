using Google.Protobuf.WellKnownTypes;
using Traffic.Core.Models;

namespace Traffic.Dashboard.Models;

// Dashboard-only display row. Deliberately not the protobuf VehicleDetection type —
// that's the versioned wire contract tracked by SchemaRegistry, and this needs a
// field (ProducerId) that isn't part of it.
public class DetectionRow
{
    public required string CameraId { get; set; }
    public required VehicleType VehicleType { get; set; }
    public required double Confidence { get; set; }
    public required Timestamp Timestamp { get; set; }
    public required string ProducerId { get; set; }
}
