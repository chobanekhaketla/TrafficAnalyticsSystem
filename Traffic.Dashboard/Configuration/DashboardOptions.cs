namespace Traffic.Dashboard.Configuration;

public class DashboardOptions
{
    public const string SectionName = "Dashboard";
}

public class DatabaseOptions
{
    public const string SectionName = "Database";

    public string ConnectionString { get; set; } = string.Empty;
}

public class AuthOptions
{
    public const string SectionName = "Auth";

    public string DashboardPassword { get; set; } = string.Empty;
}
