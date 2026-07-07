namespace Traffic.Simulator.Configuration;

public class SimulatorOptions
{
    public const string SectionName = "Simulator";

    public int RandomSeed { get; set; } = 42;

    public CameraConfig[] Cameras { get; set; } =
    [
        new() { Id = "CAM-JHB-RISSICK-01", Scenario = "Highway", IntervalMs = 800 },
        new() { Id = "CAM-JHB-ALICELN-02", Scenario = "RushHour", IntervalMs = 1500 },
        new() { Id = "CAM-JHB-SUBURB-03", Scenario = "QuietRoad", IntervalMs = 4000 }
    ];
}

public class CameraConfig
{
    public string Id { get; set; } = string.Empty;
    public string Scenario { get; set; } = "QuietRoad";
    public int IntervalMs { get; set; } = 2000;
}

public class IngestionProxyOptions
{
    public const string SectionName = "IngestionProxy";

    public string BaseUrl { get; set; } = "http://ingestor:5000";
}

public class AuthOptions
{
    public const string SectionName = "Auth";

    public string ApiKey { get; set; } = "dev-api-key-change-me";
}
