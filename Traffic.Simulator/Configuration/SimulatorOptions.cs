namespace Traffic.Simulator.Configuration;

public class SimulatorOptions
{
    public const string SectionName = "Simulator";

    public int RandomSeed { get; set; } = 42;
}

public class IngestionProxyOptions
{
    public const string SectionName = "IngestionProxy";

    public string BaseUrl { get; set; } = "http://ingestor:5000";
}

public class AuthOptions
{
    public const string SectionName = "Auth";

    public string ApiKey { get; set; } = "REDACTED_CREDENTIAL_6";
}
