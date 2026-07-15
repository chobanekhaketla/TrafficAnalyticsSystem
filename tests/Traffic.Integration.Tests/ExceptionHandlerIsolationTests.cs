// Verifies: unhandled exceptions in the Proxy pipeline return 500 with safe JSON (no stack leak)
using System.Net;
using System.Text;
using System.Text.Json;
using Traffic.Ingestion.Proxy;

namespace Traffic.Integration.Tests;

[Trait("Category", "Fast")]
public class ExceptionHandlerIsolationTests
{
    [Fact]
    public async Task UnhandledException_ReturnsSafeError_NoStackLeak()
    {
        var factory = new TestWebApplicationFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = "Host=localhost;Port=9999;Database=fake;Username=fake;Password=fake;Timeout=1",
            ["Auth:ApiKey"] = "test-api-key-ok",
            ["SchemaRegistry:BaseUrl"] = "http://localhost:1",
            ["RabbitMQ:Host"] = "localhost",
        });

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "test-api-key-ok");

        var body = JsonSerializer.Serialize(new
        {
            eventType = "VehicleDetected.v1",
            eventId = "exception-test-evt",
            idempotencyKey = "exception-test-key",
            producerId = "exception-test",
            correlationId = "exception-test-corr",
            occurredAt = DateTime.UtcNow,
            payload = Convert.ToBase64String(new byte[] { 10, 20, 30 }),
            schemaVersion = 1,
            contentType = "application/x-protobuf"
        });

        HttpContent content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/v1/telemetry", content);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var responseBody = await response.Content.ReadAsStringAsync();
        var json = JsonSerializer.Deserialize<JsonElement>(responseBody);

        var properties = new List<string>();
        foreach (var prop in json.EnumerateObject())
            properties.Add(prop.Name);

        Assert.Single(properties);
        Assert.Equal("error", properties[0]);
        Assert.Equal("An internal error occurred.", json.GetProperty("error").GetString());

        factory.Dispose();
    }
}
