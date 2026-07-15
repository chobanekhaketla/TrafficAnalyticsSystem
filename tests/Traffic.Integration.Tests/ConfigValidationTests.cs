// Verifies: each service fails at startup when required configuration is missing
extern alias engine;
extern alias dashboard;
extern alias schemaregistry;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Traffic.Integration.Tests.Fixtures;

namespace Traffic.Integration.Tests;

[Collection("IntegrationCollection")]
public class ConfigValidationTests : IntegrationTestBase
{
    private readonly IntegrationCollectionFixture _fixture;

    public ConfigValidationTests(IntegrationCollectionFixture fixture) : base(fixture)
    {
        _fixture = fixture;
    }

    private sealed class EngineFactory : WebApplicationFactory<engine::Program>
    {
        private readonly IReadOnlyDictionary<string, string?> _config;
        public EngineFactory(IReadOnlyDictionary<string, string?> config) => _config = config;
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(_config));
            return base.CreateHost(builder);
        }
    }

    private sealed class DashboardFactory : WebApplicationFactory<dashboard::Program>
    {
        private readonly IReadOnlyDictionary<string, string?> _config;
        public DashboardFactory(IReadOnlyDictionary<string, string?> config) => _config = config;
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(_config));
            return base.CreateHost(builder);
        }
    }

    private sealed class SchemaRegistryFactory : WebApplicationFactory<schemaregistry::Program>
    {
        private readonly IReadOnlyDictionary<string, string?> _config;
        public SchemaRegistryFactory(IReadOnlyDictionary<string, string?> config) => _config = config;
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(_config));
            return base.CreateHost(builder);
        }
    }

    [Fact]
    public void Engine_MissingConnectionString_Fails()
    {
        // Verifies: Engine startup fails when Database:ConnectionString is missing
        using var factory = new EngineFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = "",
            ["SchemaRegistry:BaseUrl"] = "http://localhost:1",
            ["RabbitMQ:Host"] = "localhost"
        });

        var exception = Record.Exception(() => factory.CreateClient());
        Assert.NotNull(exception);
    }

    [Fact]
    public void Engine_MissingSchemaRegistryUrl_Fails()
    {
        // Verifies: Engine startup fails when SchemaRegistry:BaseUrl is missing
        using var factory = new EngineFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = _fixture.PostgresConnectionString,
            ["SchemaRegistry:BaseUrl"] = "",
            ["RabbitMQ:Host"] = "localhost"
        });

        var exception = Record.Exception(() => factory.CreateClient());
        Assert.NotNull(exception);
    }

    [Fact]
    public void Proxy_MissingConnectionString_Fails()
    {
        // Verifies: Proxy startup fails when Database:ConnectionString is missing
        var factory = new TestWebApplicationFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = ""
        });

        var exception = Record.Exception(() => factory.CreateClient());
        Assert.NotNull(exception);
        factory.Dispose();
    }

    [Fact]
    public void SchemaRegistry_MissingConnectionString_Fails()
    {
        // Verifies: SchemaRegistry startup fails when Database:ConnectionString is missing
        using var factory = new SchemaRegistryFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = ""
        });

        var exception = Record.Exception(() => factory.CreateClient());
        Assert.NotNull(exception);
    }

    [Fact]
    public void Dashboard_MissingConnectionString_Fails()
    {
        // Verifies: Dashboard startup fails when Database:ConnectionString is missing
        using var factory = new DashboardFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = ""
        });

        var exception = Record.Exception(() => factory.CreateClient());
        Assert.NotNull(exception);
    }
}
