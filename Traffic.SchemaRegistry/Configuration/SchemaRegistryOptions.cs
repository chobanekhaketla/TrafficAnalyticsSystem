namespace Traffic.SchemaRegistry.Configuration;

public class SchemaRegistryOptions
{
    public const string SectionName = "SchemaRegistry";

    public int Port { get; set; } = 5092;
}

public class DatabaseOptions
{
    public const string SectionName = "Database";

    public string ConnectionString { get; set; } = string.Empty;
}
