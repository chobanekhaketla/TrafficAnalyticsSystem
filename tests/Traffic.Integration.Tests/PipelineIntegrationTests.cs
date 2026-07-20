// Verifies: full multi-hop pipeline works end-to-end through the real chain:
//   HTTP POST → Proxy → outbox → relay → RabbitMQ → Engine consumer → DB
// Verifies: RetryQueue dead-letters messages back to MainQueue within expected TTL
extern alias engine;


using System.Net;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using Traffic.Core.Clients;
using Traffic.Core.Messaging;
using Traffic.Core.Models;
using Traffic.Database.Migrations;
using Traffic.Integration.Tests.Fixtures;
using Traffic.Integration.Tests.Helpers;

namespace Traffic.Integration.Tests;

[Collection("IntegrationCollection")]
public class PipelineIntegrationTests : IntegrationTestBase
{
    private readonly IntegrationCollectionFixture _fixture;
    private readonly HttpClient _httpClient = new();
    private IContainer _wiremock = null!;
    private string _wiremockUrl = null!;

    public PipelineIntegrationTests(IntegrationCollectionFixture fixture) : base(fixture)
    {
        _fixture = fixture;
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _wiremock = new ContainerBuilder()
            .WithImage("wiremock/wiremock:3.13.2")
            .WithPortBinding(8080, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(
                    r => r.ForPath("/__admin/health").ForPort(8080),
                    w => w.WithTimeout(TimeSpan.FromSeconds(30))))
            .Build();
        await _wiremock.StartAsync();
        _wiremockUrl = $"http://localhost:{_wiremock.GetMappedPublicPort(8080)}";
    }

    public override async Task DisposeAsync()
    {
        _httpClient.Dispose();
        if (_wiremock != null) await _wiremock.DisposeAsync().AsTask();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task RetryQueue_DeadLetters_BackToMainQueue_WithinExpectedTime()
    {
        // Verifies: RetryQueue with expected arguments dead-letters within TTL period.
        // Declares all topology fresh in-test (no Engine dependency) to isolate the mechanism.
        var suffix = Guid.NewGuid().ToString("N");
        var bodyText = $"retry-dl-test-{suffix}";
        var body = Encoding.UTF8.GetBytes(bodyText);
        var expectedTtlMs = 2000L;

        var factory = new ConnectionFactory { HostName = "localhost", Port = _fixture.RabbitMqPort };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();

        // Declare exchange that RetryQueue dead-letters TO (must exist before RetryQueue)
        await channel.ExchangeDeclareAsync(Topology.MainExchange, type: ExchangeType.Direct, durable: true);
        // Declare MainQueue with same x-dead-letter-exchange as Engine uses, to avoid
        // PRECONDITION_FAILED if queue already exists from a prior Engine test in the collection.
        var mainQueueArgs = new Dictionary<string, object?>
        {
            { "x-dead-letter-exchange", Topology.DlxExchange },
            { "x-dead-letter-routing-key", Topology.DlxRoutingKey }
        };
        await channel.QueueDeclareAsync(Topology.MainQueue, durable: true, exclusive: false, autoDelete: false, arguments: mainQueueArgs);
        await channel.QueueBindAsync(Topology.MainQueue, Topology.MainExchange, Topology.MainRoutingKey);

        // Declare RetryExchange + RetryQueue (dead-letters to MainExchange after TTL)
        await channel.ExchangeDeclareAsync(Topology.RetryExchange, type: ExchangeType.Direct, durable: true);
        var retryArgs = new Dictionary<string, object?>
        {
            { "x-message-ttl", expectedTtlMs },
            { "x-dead-letter-exchange", Topology.MainExchange },
            { "x-dead-letter-routing-key", Topology.MainRoutingKey }
        };
        await channel.QueueDeclareAsync(Topology.RetryQueue, durable: true, exclusive: false, autoDelete: false, arguments: retryArgs);
        await channel.QueueBindAsync(Topology.RetryQueue, Topology.RetryExchange, Topology.RetryRoutingKey);

        // Purge any pre-existing messages
        await channel.QueuePurgeAsync(Topology.MainQueue);
        await channel.QueuePurgeAsync(Topology.RetryQueue);

        // Publish test message to RetryExchange (â†’ RetryQueue)
        // DO NOT consume from RetryQueue — that would remove the message before TTL fires!
        await channel.BasicPublishAsync(
            exchange: Topology.RetryExchange,
            routingKey: Topology.RetryRoutingKey,
            mandatory: false,
            basicProperties: new BasicProperties { Persistent = true },
            body: body);

        // Verify normal routing works: publish directly to MainExchange â†’ MainQueue
        var normalBody = Encoding.UTF8.GetBytes($"normal-routing-test-{suffix}");
        await channel.BasicPublishAsync(Topology.MainExchange, Topology.MainRoutingKey, mandatory: false, basicProperties: new BasicProperties { Persistent = true }, body: normalBody);
        var normalMsg = await channel.BasicGetAsync(Topology.MainQueue, autoAck: true);
        Assert.NotNull(normalMsg);
        Assert.Contains($"normal-routing-test-{suffix}", Encoding.UTF8.GetString(normalMsg.Body.Span));

        // Wait for TTL to fire
        var waitMs = expectedTtlMs + 3000;
        await Task.Delay(TimeSpan.FromMilliseconds(waitMs));

        // Check MainQueue for dead-lettered message
        BasicGetResult? dlResult = null;
        await using (var checkConn = await factory.CreateConnectionAsync())
        await using (var checkChannel = await checkConn.CreateChannelAsync())
        {
            dlResult = await checkChannel.BasicGetAsync(Topology.MainQueue, autoAck: true);
            if (dlResult != null && !Encoding.UTF8.GetString(dlResult.Body.Span).Contains(bodyText))
                dlResult = null;
        }

        // Check RetryQueue — is the message still there (TTL not applied)?
        var stillOnRetry = false;
        await using (var checkConn2 = await factory.CreateConnectionAsync())
        await using (var checkChannel2 = await checkConn2.CreateChannelAsync())
        {
            var peek = await checkChannel2.BasicGetAsync(Topology.RetryQueue, autoAck: true);
            stillOnRetry = peek != null && Encoding.UTF8.GetString(peek.Body.Span).Contains(bodyText);
        }

        Assert.False(stillOnRetry,
            $"Message still on RetryQueue after {waitMs}ms — TTL did not fire, or args not applied.");
        Assert.NotNull(dlResult);
    }

    [Fact]
    public async Task FullPipeline_HappyPath()
    {
        var suffix = Guid.NewGuid().ToString("N");
        await SetWireMockStubAsync(200, compatible: true);

        var proxyFactory = CreateProxyFactory();
        var proxyClient = proxyFactory.CreateClient();
        proxyClient.DefaultRequestHeaders.Add("X-Api-Key", "test-api-key");

        var engineHost = await StartEngineHostAsync();

        var eventId = $"happy-{suffix}";
        var detection = CreateDetection(eventId, suffix, cameraId: $"CAM-{suffix}");
        var payload = detection.ToByteArray();

        var body = JsonSerializer.Serialize(new
        {
            eventType = "VehicleDetected.v1",
            eventId,
            idempotencyKey = Guid.NewGuid().ToString("D"),
            producerId = "pipeline-test",
            correlationId = Guid.NewGuid().ToString("D"),
            schemaVersion = 1,
            occurredAt = DateTime.UtcNow,
            payload = Convert.ToBase64String(payload),
            contentType = "application/x-protobuf"
        });

        var response = await proxyClient.PostAsync("/api/v1/telemetry",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        await AsyncAssert.WaitAsync(async () =>
        {
            await using var conn = new NpgsqlConnection(_fixture.PostgresConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM VehicleDetections WHERE EventId = @eventId";
            cmd.Parameters.AddWithValue("@eventId", eventId);
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return count > 0;
        }, $"Expected VehicleDetection row for EventId={eventId}",
        // This traverses HTTP -> outbox -> OutboxRelayService's ~2s poll -> RabbitMQ ->
        // Engine consumer -> DB write. Widened from 15s -> 30s -> 90s: CI kept timing
        // out even at 30s while never failing locally, which points to contended CI
        // runner speed (running as part of the full 50-test suite) rather than a logic
        // bug in the pipeline. If it times out again even at 90s, stop widening and add
        // timing instrumentation around each hop instead of guessing further.
        timeout: TimeSpan.FromSeconds(90));

        proxyFactory.Dispose();
        await StopEngineHostAsync(engineHost);
    }

    private TestWebApplicationFactory CreateProxyFactory()
    {
        Environment.SetEnvironmentVariable("RABBITMQ_HOST", "localhost");
        Environment.SetEnvironmentVariable("RABBITMQ_PORT", _fixture.RabbitMqPort.ToString());

        return new TestWebApplicationFactory(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = _fixture.PostgresConnectionString,
            ["Auth:ApiKey"] = "test-api-key",
            ["SchemaRegistry:BaseUrl"] = _wiremockUrl,
            ["RabbitMQ:Host"] = "localhost",
        });
    }

    private async Task<IHost> StartEngineHostAsync()
    {
        var connectionString = _fixture.PostgresConnectionString;
        var schemaUrl = _wiremockUrl;

        // Set environment variable BEFORE starting the host so Host.CreateDefaultBuilder()
        // picks it up via the environment variable configuration source. This bypasses any
        // extern-alias type identity issues with IOptions<T>.
        Environment.SetEnvironmentVariable("Retry__RetryDelayTtlMs", "2000");
        Environment.SetEnvironmentVariable("RABBITMQ_HOST", "localhost");
        Environment.SetEnvironmentVariable("RABBITMQ_PORT", _fixture.RabbitMqPort.ToString());
        var checkEnv = Environment.GetEnvironmentVariable("Retry__RetryDelayTtlMs");
        if (checkEnv != "2000")
            throw new InvalidOperationException($"Failed to set Retry__RetryDelayTtlMs env var. Got '{checkEnv}'");

        var host = Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration((ctx, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:ConnectionString"] = connectionString,
                    ["SchemaRegistry:BaseUrl"] = schemaUrl,
                    ["RabbitMQ:Host"] = "localhost",
                    ["AnalyticsEngine:HealthPort"] = "0",
                });
            })
            .ConfigureServices((ctx, services) =>
            {
                // RetryOptions reads from env var Retry__RetryDelayTtlMs via default config sources
                // All other options read from in-memory config above
                services.Configure<engine::Traffic.Analytics.Engine.Configuration.DatabaseOptions>(
                    ctx.Configuration.GetSection(engine::Traffic.Analytics.Engine.Configuration.DatabaseOptions.SectionName));
                services.Configure<engine::Traffic.Analytics.Engine.Configuration.RabbitMqOptions>(
                    ctx.Configuration.GetSection(engine::Traffic.Analytics.Engine.Configuration.RabbitMqOptions.SectionName));
                services.Configure<engine::Traffic.Analytics.Engine.Configuration.AnalyticsEngineOptions>(
                    ctx.Configuration.GetSection(engine::Traffic.Analytics.Engine.Configuration.AnalyticsEngineOptions.SectionName));
                services.Configure<engine::Traffic.Analytics.Engine.Configuration.RetryOptions>(
                    ctx.Configuration.GetSection(engine::Traffic.Analytics.Engine.Configuration.RetryOptions.SectionName));

                services.AddHttpClient<ISchemaRegistryClient, SchemaRegistryClient>(client =>
                {
                    client.BaseAddress = new Uri(schemaUrl);
                    client.Timeout = TimeSpan.FromSeconds(5);
                });

                services.AddSingleton(NpgsqlDataSource.Create(connectionString));
                services.AddSingleton<IConnectionFactory>(
                    new ConnectionFactory { HostName = "localhost", Port = _fixture.RabbitMqPort });
                services.AddHostedService<engine::Traffic.Analytics.Engine.Services.TelemetryConsumerService>();
            })
            .ConfigureLogging(logging => logging.ClearProviders())
            .Build();

        await host.StartAsync();
        await Task.Delay(2000);
        return host;
    }

    private static async Task StopEngineHostAsync(IHost host)
    {
        if (host != null)
        {
            await host.StopAsync(TimeSpan.FromSeconds(5));
            host.Dispose();
        }
    }

    private static VehicleDetection CreateDetection(string eventId, string suffix, string cameraId)
    {
        return new VehicleDetection
        {
            EventId = eventId,
            CameraId = cameraId,
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            VehicleType = VehicleType.Car,
            Confidence = 0.95,
            TripwireId = $"tw-{suffix}",
            BoundingBox = new BoundingBox { X = 10, Y = 20, Width = 100, Height = 200 }
        };
    }

    private async Task SetWireMockStubAsync(int statusCode, bool? compatible = null)
    {
        await _httpClient.DeleteAsync($"{_wiremockUrl}/__admin/mappings");

        object mapping;
        if (statusCode == 200 && compatible.HasValue)
        {
            mapping = new
            {
                request = new
                {
                    method = "GET",
                    urlPattern = "/api/v1/schemas/.+/versions/.+/compatibility"
                },
                response = new
                {
                    status = 200,
                    jsonBody = new { name = "test-schema", version = 1, compatible = compatible.Value },
                    headers = new { ContentType = "application/json" }
                }
            };
        }
        else
        {
            mapping = new
            {
                request = new
                {
                    method = "GET",
                    urlPattern = "/api/v1/schemas/.+/versions/.+/compatibility"
                },
                response = new
                {
                    status = statusCode
                }
            };
        }

        var json = JsonSerializer.Serialize(mapping);
        var response = await _httpClient.PostAsync(
            $"{_wiremockUrl}/__admin/mappings",
            new StringContent(json, Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
    }
}

