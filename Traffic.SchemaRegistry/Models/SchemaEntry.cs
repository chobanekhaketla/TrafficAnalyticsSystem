namespace Traffic.SchemaRegistry.Models;

public class SchemaEntry
{
    public int Version { get; set; }
    public string SchemaText { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public class RegisterSchemaRequest
{
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; }
    public string SchemaText { get; set; } = string.Empty;
}
