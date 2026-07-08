using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Traffic.Ingestion.Proxy;

namespace Traffic.Integration.Tests;

public sealed class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly IReadOnlyDictionary<string, string?> _config;

    public TestWebApplicationFactory(IReadOnlyDictionary<string, string?> config)
    {
        _config = config;
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(_config));
        return base.CreateHost(builder);
    }
}
