using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Traffic.Ingestion.Proxy.Services;

namespace Traffic.Integration.Tests;

public class ApiKeyAuthenticationHandlerTests
{
    private static async Task<string> TestAuthAsync(string? apiKeyHeader)
    {
        var host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddAuthentication(ApiKeyAuthenticationHandler.ApiKeyHeaderName)
                            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                                ApiKeyAuthenticationHandler.ApiKeyHeaderName,
                                options => options.ApiKey = "valid-key");
                    })
                    .Configure(app =>
                    {
                        app.UseAuthentication();
                        app.Run(async context =>
                        {
                            if (context.User.Identity?.IsAuthenticated == true)
                                await context.Response.WriteAsync("authenticated");
                            else
                                await context.Response.WriteAsync("anonymous");
                        });
                    });
            })
            .StartAsync();

        var client = host.GetTestClient();
        if (apiKeyHeader != null)
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKeyHeader);

        var response = await client.GetAsync("/");
        var body = await response.Content.ReadAsStringAsync();
        host.Dispose();
        return body;
    }

    [Fact]
    public async Task ValidKey_ReturnsAuthenticated()
    {
        var result = await TestAuthAsync("valid-key");
        Assert.Equal("authenticated", result);
    }

    [Fact]
    public async Task WrongKey_ReturnsAnonymous()
    {
        var result = await TestAuthAsync("wrong-key");
        Assert.Equal("anonymous", result);
    }

    [Fact]
    public async Task MissingKey_ReturnsAnonymous()
    {
        var result = await TestAuthAsync(null);
        Assert.Equal("anonymous", result);
    }
}
