namespace Traffic.Ingestion.Proxy.Configuration;

public class IngestionProxyOptions
{
    public const string SectionName = "IngestionProxy";

    public string BaseUrl { get; set; } = "http://0.0.0.0:5000";
}

public class RabbitMqOptions
{
    public const string SectionName = "RabbitMQ";

    public string Host { get; set; } = "rabbitmq";
    public string QueueName { get; set; } = "traffic_data";
}

public class DatabaseOptions
{
    public const string SectionName = "Database";

    public string ConnectionString { get; set; } = string.Empty;
}

public class AuthOptions
{
    public const string SectionName = "Auth";

    public string ApiKey { get; set; } = "REDACTED_CREDENTIAL_6";
}