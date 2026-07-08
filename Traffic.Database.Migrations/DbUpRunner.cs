using System.Reflection;
using DbUp;

namespace Traffic.Database.Migrations;

public static class DbUpRunner
{
    public static void Run(string connectionString)
    {
        var result = DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly())
            .LogToConsole()
            .Build()
            .PerformUpgrade();

        if (!result.Successful)
        {
            throw new InvalidOperationException(
                "Database migration failed", result.Error);
        }
    }
}
