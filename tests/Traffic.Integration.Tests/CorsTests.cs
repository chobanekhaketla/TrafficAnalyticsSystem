// Verifies: CORS policy allows expected origins and rejects unexpected origins
using Traffic.Integration.Tests.Fixtures;

namespace Traffic.Integration.Tests;

[Collection("IntegrationCollection")]
public class CorsTests : IntegrationTestBase
{
    private readonly IntegrationCollectionFixture _fixture;

    public CorsTests(IntegrationCollectionFixture fixture) : base(fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task AllowedOrigin_ReturnsCorsHeaders()
    {
        // Verifies: request from allowed origin http://localhost:5158 includes Access-Control-Allow-Origin
        var factory = new TestWebApplicationFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = _fixture.PostgresConnectionString,
            ["Auth:ApiKey"] = "test-api-key",
            ["SchemaRegistry:BaseUrl"] = "http://localhost:1",
            ["RabbitMQ:Host"] = "localhost",
        });

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", "http://localhost:5158");

        var response = await client.GetAsync("/health");

        Assert.True(response.Headers.Contains("Access-Control-Allow-Origin"),
            "Response should include Access-Control-Allow-Origin for allowed origin");
        var headerValue = response.Headers.GetValues("Access-Control-Allow-Origin").FirstOrDefault();
        Assert.Equal("http://localhost:5158", headerValue);

        factory.Dispose();
    }

    [Fact]
    public async Task DisallowedOrigin_NoCorsHeaders()
    {
        // Verifies: request from disallowed origin https://evil.com does not include Access-Control-Allow-Origin
        var factory = new TestWebApplicationFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = _fixture.PostgresConnectionString,
            ["Auth:ApiKey"] = "test-api-key",
            ["SchemaRegistry:BaseUrl"] = "http://localhost:1",
            ["RabbitMQ:Host"] = "localhost",
        });

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", "https://evil.com");

        var response = await client.GetAsync("/health");

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"),
            "Response should NOT include Access-Control-Allow-Origin for disallowed origin");

        factory.Dispose();
    }
}
