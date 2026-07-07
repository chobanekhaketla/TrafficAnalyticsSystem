using Google.Protobuf.WellKnownTypes;
using Traffic.Core.Models;

namespace Traffic.Simulator.Services;

public static class ScenarioGenerators
{
    private static readonly Traffic.Core.Models.VehicleType[] AllTypes =
        [Traffic.Core.Models.VehicleType.Car, Traffic.Core.Models.VehicleType.Truck,
         Traffic.Core.Models.VehicleType.Motorcycle, Traffic.Core.Models.VehicleType.Bus];

    private static readonly string[] Tripwires =
        ["Line_Northbound_Entry", "Line_Southbound_Exit", "Lane_01_Cross"];

    public static VehicleDetection GenerateRushHour(Random random, string cameraId)
    {
        return new VehicleDetection
        {
            EventId = Guid.NewGuid().ToString()[..8].ToUpperInvariant(),
            CameraId = cameraId,
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            VehicleType = WeightedRandom(random, AllTypes, [50, 25, 15, 10]),
            Confidence = Math.Round(random.NextDouble() * (0.99 - 0.70) + 0.70, 2),
            TripwireId = Tripwires[random.Next(Tripwires.Length)],
            BoundingBox = new BoundingBox
            {
                X = random.Next(100, 800),
                Y = random.Next(200, 900),
                Width = random.Next(80, 200),
                Height = random.Next(80, 200)
            }
        };
    }

    public static VehicleDetection GenerateQuietRoad(Random random, string cameraId)
    {
        return new VehicleDetection
        {
            EventId = Guid.NewGuid().ToString()[..8].ToUpperInvariant(),
            CameraId = cameraId,
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            VehicleType = WeightedRandom(random, AllTypes, [70, 10, 15, 5]),
            Confidence = Math.Round(random.NextDouble() * (0.95 - 0.50) + 0.50, 2),
            TripwireId = Tripwires[random.Next(Tripwires.Length)],
            BoundingBox = new BoundingBox
            {
                X = random.Next(50, 400),
                Y = random.Next(100, 500),
                Width = random.Next(60, 150),
                Height = random.Next(60, 150)
            }
        };
    }

    public static VehicleDetection GenerateHighway(Random random, string cameraId)
    {
        return new VehicleDetection
        {
            EventId = Guid.NewGuid().ToString()[..8].ToUpperInvariant(),
            CameraId = cameraId,
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            VehicleType = WeightedRandom(random, AllTypes, [35, 40, 5, 20]),
            Confidence = Math.Round(random.NextDouble() * (0.99 - 0.80) + 0.80, 2),
            TripwireId = Tripwires[random.Next(Tripwires.Length)],
            BoundingBox = new BoundingBox
            {
                X = random.Next(300, 1600),
                Y = random.Next(400, 1000),
                Width = random.Next(120, 300),
                Height = random.Next(120, 300)
            }
        };
    }

    private static T WeightedRandom<T>(Random random, T[] items, int[] weights) where T : notnull
    {
        int total = 0;
        foreach (var w in weights) total += w;
        int roll = random.Next(total);
        int cumulative = 0;
        for (int i = 0; i < items.Length; i++)
        {
            cumulative += weights[i];
            if (roll < cumulative) return items[i];
        }
        return items[^1];
    }
}
