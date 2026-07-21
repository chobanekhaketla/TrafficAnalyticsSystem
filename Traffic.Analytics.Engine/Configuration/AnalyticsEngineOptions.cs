namespace Traffic.Analytics.Engine.Configuration;

public class AnalyticsEngineOptions
{
    public const string SectionName = "AnalyticsEngine";

    public string HealthPort { get; set; } = "5091";
}

public class DatabaseOptions
{
    public const string SectionName = "Database";

    public string ConnectionString { get; set; } = string.Empty;
}

public class RabbitMqOptions
{
    public const string SectionName = "RabbitMQ";

    public string Host { get; set; } = "rabbitmq";
    public int Port { get; set; } = 5672;
    public string Username { get; set; } = "guest";
    public string Password { get; set; } = "guest";
}

public class RetryOptions
{
    public const string SectionName = "Retry";

    public int RetryDelayTtlMs { get; set; } = 30000;
}