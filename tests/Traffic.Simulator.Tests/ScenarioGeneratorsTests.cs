using Traffic.Core.Models;
using Traffic.Simulator.Services;

namespace Traffic.Simulator.Tests;

public class ScenarioGeneratorsTests
{
    [Fact]
    public void RushHour_Distribution_MatchesExpectedWeights()
    {
        // Design guarantee: RushHour generates vehicle types per [50,25,15,10] weight distribution
        var random = new Random(42);
        var counts = new Dictionary<VehicleType, int>
        {
            [VehicleType.Car] = 0,
            [VehicleType.Truck] = 0,
            [VehicleType.Motorcycle] = 0,
            [VehicleType.Bus] = 0
        };
        const int iterations = 10000;
        for (int i = 0; i < iterations; i++)
        {
            var detection = ScenarioGenerators.GenerateRushHour(random, "CAM-TEST");
            counts[detection.VehicleType]++;
        }

        Assert.InRange(counts[VehicleType.Car], 4500, 5500);
        Assert.InRange(counts[VehicleType.Truck], 2000, 3000);
        Assert.InRange(counts[VehicleType.Motorcycle], 1000, 2000);
        Assert.InRange(counts[VehicleType.Bus], 500, 1500);
    }

    [Fact]
    public void QuietRoad_Distribution_MatchesExpectedWeights()
    {
        // Design guarantee: QuietRoad generates vehicle types per [70,10,15,5] weight distribution
        var random = new Random(42);
        var counts = new Dictionary<VehicleType, int>
        {
            [VehicleType.Car] = 0,
            [VehicleType.Truck] = 0,
            [VehicleType.Motorcycle] = 0,
            [VehicleType.Bus] = 0
        };
        const int iterations = 10000;
        for (int i = 0; i < iterations; i++)
        {
            var detection = ScenarioGenerators.GenerateQuietRoad(random, "CAM-TEST");
            counts[detection.VehicleType]++;
        }

        Assert.InRange(counts[VehicleType.Car], 6500, 7500);
        Assert.InRange(counts[VehicleType.Truck], 500, 1500);
        Assert.InRange(counts[VehicleType.Motorcycle], 1000, 2000);
        Assert.InRange(counts[VehicleType.Bus], 0, 1000);
    }

    [Fact]
    public void Highway_Distribution_MatchesExpectedWeights()
    {
        // Design guarantee: Highway generates vehicle types per [35,40,5,20] weight distribution
        var random = new Random(42);
        var counts = new Dictionary<VehicleType, int>
        {
            [VehicleType.Car] = 0,
            [VehicleType.Truck] = 0,
            [VehicleType.Motorcycle] = 0,
            [VehicleType.Bus] = 0
        };
        const int iterations = 10000;
        for (int i = 0; i < iterations; i++)
        {
            var detection = ScenarioGenerators.GenerateHighway(random, "CAM-TEST");
            counts[detection.VehicleType]++;
        }

        Assert.InRange(counts[VehicleType.Car], 3000, 4000);
        Assert.InRange(counts[VehicleType.Truck], 3500, 4500);
        Assert.InRange(counts[VehicleType.Motorcycle], 0, 1000);
        Assert.InRange(counts[VehicleType.Bus], 1500, 2500);
    }

    [Fact]
    public void RushHour_Confidence_InExpectedRange()
    {
        // Design guarantee: RushHour confidence is clamped to [0.70, 0.99]
        var random = new Random(42);
        for (int i = 0; i < 1000; i++)
        {
            var detection = ScenarioGenerators.GenerateRushHour(random, "CAM-TEST");
            Assert.InRange(detection.Confidence, 0.70, 0.99);
        }
    }

    [Fact]
    public void QuietRoad_Confidence_InExpectedRange()
    {
        // Design guarantee: QuietRoad confidence is clamped to [0.50, 0.95]
        var random = new Random(42);
        for (int i = 0; i < 1000; i++)
        {
            var detection = ScenarioGenerators.GenerateQuietRoad(random, "CAM-TEST");
            Assert.InRange(detection.Confidence, 0.50, 0.95);
        }
    }

    [Fact]
    public void Highway_Confidence_InExpectedRange()
    {
        // Design guarantee: Highway confidence is clamped to [0.80, 0.99]
        var random = new Random(42);
        for (int i = 0; i < 1000; i++)
        {
            var detection = ScenarioGenerators.GenerateHighway(random, "CAM-TEST");
            Assert.InRange(detection.Confidence, 0.80, 0.99);
        }
    }

    [Fact]
    public void SameSeed_ProducesDeterministicOutput()
    {
        // Design guarantee: Identical Random seed + camera ID yields identical event sequences
        var random1 = new Random(99);
        var random2 = new Random(99);
        for (int i = 0; i < 100; i++)
        {
            var d1 = ScenarioGenerators.GenerateRushHour(random1, "CAM-DET");
            var d2 = ScenarioGenerators.GenerateRushHour(random2, "CAM-DET");
            Assert.Equal(d1.VehicleType, d2.VehicleType);
            Assert.Equal(d1.Confidence, d2.Confidence);
            Assert.Equal(d1.TripwireId, d2.TripwireId);
        }
    }

    [Fact]
    public void AllDetections_HaveRequiredFields()
    {
        // Design guarantee: Every VehicleDetection from any generator has all required fields populated
        var random = new Random(42);
        var generators = new Func<Random, string, VehicleDetection>[]
        {
            ScenarioGenerators.GenerateRushHour,
            ScenarioGenerators.GenerateQuietRoad,
            ScenarioGenerators.GenerateHighway
        };
        foreach (var gen in generators)
        {
            for (int i = 0; i < 50; i++)
            {
                var d = gen(random, "CAM-VALIDATE");
                Assert.False(string.IsNullOrEmpty(d.EventId));
                Assert.False(string.IsNullOrEmpty(d.CameraId));
                Assert.True(Enum.IsDefined(typeof(VehicleType), d.VehicleType));
                Assert.InRange(d.Confidence, 0.0, 1.0);
                Assert.NotNull(d.Timestamp);
                Assert.False(string.IsNullOrEmpty(d.TripwireId));
                Assert.NotNull(d.BoundingBox);
            }
        }
    }

    [Fact]
    public void EventId_IsEightUppercaseHexChars()
    {
        // Design guarantee: EventId is first 8 chars of a GUID, uppercased
        var random = new Random(42);
        var detection = ScenarioGenerators.GenerateRushHour(random, "CAM-TEST");
        Assert.Equal(8, detection.EventId.Length);
        foreach (char c in detection.EventId)
        {
            Assert.True((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'));
        }
    }

    [Fact]
    public void DifferentGenerations_HaveDifferentEventIds()
    {
        // Design guarantee: Each call generates a unique EventId via Guid.NewGuid
        var random = new Random(1);
        var ids = new HashSet<string>();
        for (int i = 0; i < 100; i++)
        {
            var d = ScenarioGenerators.GenerateRushHour(random, "CAM-TEST");
            Assert.True(ids.Add(d.EventId));
        }
    }
}
