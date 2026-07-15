using Testcontainers.PostgreSql;
using Traffic.Database.Migrations;

namespace Traffic.Dashboard.Tests;

public class DashboardCollectionFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:latest")
        .WithDatabase("TrafficDb")
        .WithUsername("admin")
        .WithPassword("password")
        .Build();

    private bool _migrated;

    public string ConnectionString => _postgres.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        RunMigrationsOnce();
    }

    public async Task DisposeAsync()
    {
        await _postgres.DisposeAsync();
    }

    private void RunMigrationsOnce()
    {
        if (!_migrated)
        {
            DbUpRunner.Run(ConnectionString);
            _migrated = true;
        }
    }
}

[CollectionDefinition("DashboardCollection")]
public class DashboardCollection : ICollectionFixture<DashboardCollectionFixture>
{
}
