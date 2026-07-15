// Verifies: POST /api/v1/schemas with valid data → 201 Created + Location header
// Verifies: Duplicate registration → 409 Conflict
// Verifies: Missing required fields → 400 BadRequest
// Verifies: GET /api/v1/schemas/{name}/versions/{version}/compatibility → correct boolean
// Verifies: GET /api/v1/schemas/{name}/versions returns empty/populated arrays
// Verifies: GET /health, GET /ready → 200
// Verifies: VehicleDetection v1 is present after startup seed
extern alias schemaregistry;

using System.Net;
using System.Text;
using System.Text.Json;
using Npgsql;
using Traffic.Integration.Tests.Fixtures;

namespace Traffic.Integration.Tests;

[Collection("IntegrationCollection")]
public class SchemaRegistryEndpointTests : IntegrationTestBase
{
    private readonly IntegrationCollectionFixture _fixture;

    public SchemaRegistryEndpointTests(IntegrationCollectionFixture fixture) : base(fixture)
    {
        _fixture = fixture;
    }

    private SchemaRegistryTestFactory CreateFactory()
    {
        return new SchemaRegistryTestFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = _fixture.PostgresConnectionString,
        });
    }

    [Fact]
    public async Task RegisterValidSchema_Returns201WithLocation()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var factory = CreateFactory();
        var client = factory.CreateClient();

        var body = JsonSerializer.Serialize(new
        {
            name = $"TestSchema-{suffix}",
            version = 1,
            schemaText = "protobuf: traffic.test.v1.TestMessage"
        });

        var response = await client.PostAsync("/api/v1/schemas",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(response.Headers.Location);
        Assert.Contains($"/api/v1/schemas/TestSchema-{suffix}/versions/1", response.Headers.Location.OriginalString);

        factory.Dispose();
    }

    [Fact]
    public async Task DuplicateRegistration_Returns409()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var factory = CreateFactory();
        var client = factory.CreateClient();

        var body = JsonSerializer.Serialize(new
        {
            name = $"DupSchema-{suffix}",
            version = 1,
            schemaText = "protobuf: traffic.dup.v1.Message"
        });
        var content = new StringContent(body, Encoding.UTF8, "application/json");

        var first = await client.PostAsync("/api/v1/schemas", content);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await client.PostAsync("/api/v1/schemas", content);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        factory.Dispose();
    }

    [Theory]
    [InlineData("", 1, "valid")]
    [InlineData("ValidName", 0, "valid")]
    [InlineData("ValidName", 1, "")]
    public async Task MissingRequiredFields_Returns400(string name, int version, string schemaText)
    {
        var factory = CreateFactory();
        var client = factory.CreateClient();

        var body = JsonSerializer.Serialize(new
        {
            name,
            version,
            schemaText
        });

        var response = await client.PostAsync("/api/v1/schemas",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        factory.Dispose();
    }

    [Fact]
    public async Task CompatibilityEndpoint_RegisteredSchema_ReturnsCompatible()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var factory = CreateFactory();
        var client = factory.CreateClient();

        var body = JsonSerializer.Serialize(new
        {
            name = $"CompSchema-{suffix}",
            version = 1,
            schemaText = "protobuf: traffic.comp.v1.Message"
        });
        var registerResponse = await client.PostAsync("/api/v1/schemas",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, registerResponse.StatusCode);

        var compatResponse = await client.GetAsync($"/api/v1/schemas/CompSchema-{suffix}/versions/1/compatibility");
        Assert.Equal(HttpStatusCode.OK, compatResponse.StatusCode);
        var compatJson = JsonSerializer.Deserialize<JsonElement>(
            await compatResponse.Content.ReadAsStringAsync());
        Assert.True(compatJson.GetProperty("compatible").GetBoolean());

        factory.Dispose();
    }

    [Fact]
    public async Task CompatibilityEndpoint_UnregisteredSchema_ReturnsNotCompatible()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var factory = CreateFactory();
        var client = factory.CreateClient();
        var name = $"Unknown-{suffix}";

        var response = await client.GetAsync($"/api/v1/schemas/{name}/versions/1/compatibility");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        Assert.False(json.GetProperty("compatible").GetBoolean());

        factory.Dispose();
    }

    [Fact]
    public async Task ListVersions_UnknownName_ReturnsEmpty()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var factory = CreateFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync($"/api/v1/schemas/Unknown-{suffix}/versions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, json.GetArrayLength());

        factory.Dispose();
    }

    [Fact]
    public async Task ListVersions_AfterRegistration_ReturnsPopulated()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var factory = CreateFactory();
        var client = factory.CreateClient();

        var body = JsonSerializer.Serialize(new
        {
            name = $"ListSchema-{suffix}",
            version = 1,
            schemaText = "protobuf: traffic.list.v1.Message"
        });
        await client.PostAsync("/api/v1/schemas",
            new StringContent(body, Encoding.UTF8, "application/json"));

        var response = await client.GetAsync($"/api/v1/schemas/ListSchema-{suffix}/versions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        Assert.True(json.GetArrayLength() > 0);

        factory.Dispose();
    }

    [Fact]
    public async Task HealthEndpoint_Returns200()
    {
        var factory = CreateFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        Assert.Equal("healthy", json.GetProperty("status").GetString());

        factory.Dispose();
    }

    [Fact]
    public async Task ReadyEndpoint_Returns200()
    {
        var factory = CreateFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        Assert.Equal("ready", json.GetProperty("status").GetString());

        factory.Dispose();
    }

    [Fact]
    public async Task StartupSeed_VehicleDetectionV1_PresentAfterBoot()
    {
        var factory = CreateFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/schemas/VehicleDetected.v1/versions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        Assert.True(json.GetArrayLength() > 0, "Expected VehicleDetected.v1 from startup seed");

        var firstEntry = json[0];
        Assert.Equal(1, firstEntry.GetProperty("version").GetInt32());

        factory.Dispose();
    }
}
