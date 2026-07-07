using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Traffic.Core.Models;

namespace Traffic.Core.Tests;

public class VehicleDetectionProtoTests
{
    [Fact]
    public void Serialize_RoundTrip_ProducesEqualDetection()
    {
        var original = new VehicleDetection
        {
            EventId = "EVT-001",
            CameraId = "CAM-TEST-01",
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            VehicleType = VehicleType.Car,
            Confidence = 0.95,
            TripwireId = "Line_Northbound_Entry",
            BoundingBox = new BoundingBox
            {
                X = 100, Y = 200, Width = 150, Height = 300
            }
        };

        byte[] bytes = original.ToByteArray();
        var parsed = VehicleDetection.Parser.ParseFrom(bytes);

        Assert.Equal(original.EventId, parsed.EventId);
        Assert.Equal(original.CameraId, parsed.CameraId);
        Assert.Equal(original.VehicleType, parsed.VehicleType);
        Assert.Equal(original.Confidence, parsed.Confidence);
        Assert.Equal(original.TripwireId, parsed.TripwireId);
        Assert.Equal(original.BoundingBox.X, parsed.BoundingBox.X);
        Assert.Equal(original.BoundingBox.Y, parsed.BoundingBox.Y);
    }

    [Theory]
    [InlineData(VehicleType.Car)]
    [InlineData(VehicleType.Truck)]
    [InlineData(VehicleType.Motorcycle)]
    [InlineData(VehicleType.Bus)]
    public void Serialize_VariousVehicleTypes_ArePreserved(VehicleType vehicleType)
    {
        var detection = new VehicleDetection
        {
            EventId = "EVT-002",
            CameraId = "CAM-TEST-02",
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            VehicleType = vehicleType,
            Confidence = 0.85,
            BoundingBox = new BoundingBox { X = 0, Y = 0, Width = 100, Height = 100 }
        };

        byte[] bytes = detection.ToByteArray();
        var parsed = VehicleDetection.Parser.ParseFrom(bytes);

        Assert.Equal(vehicleType, parsed.VehicleType);
    }

    [Fact]
    public void EmptyBoundingBox_IsNull()
    {
        var detection = new VehicleDetection
        {
            EventId = "EVT-003",
            CameraId = "CAM-TEST-03",
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            VehicleType = VehicleType.Car,
            Confidence = 0.9
        };

        byte[] bytes = detection.ToByteArray();
        var parsed = VehicleDetection.Parser.ParseFrom(bytes);

        Assert.Null(parsed.BoundingBox);
    }
}
