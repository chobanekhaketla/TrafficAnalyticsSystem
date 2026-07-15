using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Traffic.Core.Messages;
using Traffic.Simulator.Configuration;
using Traffic.Simulator.Services;

namespace Traffic.Simulator.Tests;

public class TestableCameraSimulationService : CameraSimulationService
{
    public TestableCameraSimulationService(
        IHttpClientFactory httpClientFactory,
        IOptions<AuthOptions> authOptions,
        IOptions<SimulatorOptions> simulatorOptions,
        ILogger<CameraSimulationService> logger)
        : base(httpClientFactory, authOptions, simulatorOptions, logger) { }

    public Task PublicExecuteAsync(CancellationToken cancellationToken)
        => ExecuteAsync(cancellationToken);
}

public class CaptureHandler : HttpMessageHandler
{
    public List<string> Bodies { get; } = [];
    public bool ThrowOnCancel { get; set; } = true;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (ThrowOnCancel) cancellationToken.ThrowIfCancellationRequested();
        Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
    }
}

public class CameraSimulationServiceTests
{
    [Fact]
    public async Task UnknownScenario_ThrowsInvalidOperationException()
    {
        // Design guarantee: Unknown scenario names in camera config throw InvalidOperationException from the switch expression
        var handler = new CaptureHandler();
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var authOptions = Options.Create(new AuthOptions { ApiKey = "test-key" });
        var simOptions = Options.Create(new SimulatorOptions
        {
            RandomSeed = 42,
            Cameras = [new CameraConfig { Id = "CAM-UNKNOWN", Scenario = "BogusScenario", IntervalMs = 50000 }]
        });
        var logger = new Mock<ILogger<CameraSimulationService>>();

        var sut = new TestableCameraSimulationService(httpClientFactory.Object, authOptions, simOptions, logger.Object);
        var cts = new CancellationTokenSource();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.PublicExecuteAsync(cts.Token));
        Assert.Contains("BogusScenario", ex.Message);
    }

    [Fact]
    public async Task GracefulShutdown_NoUnhandledException()
    {
        // Design guarantee: OperationCanceledException is caught and the loop exits cleanly
        var handler = new CaptureHandler();
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var authOptions = Options.Create(new AuthOptions { ApiKey = "test-key" });
        var simOptions = Options.Create(new SimulatorOptions
        {
            RandomSeed = 42,
            Cameras = [new CameraConfig { Id = "CAM-GRACEFUL", Scenario = "RushHour", IntervalMs = 10 }]
        });
        var logger = new Mock<ILogger<CameraSimulationService>>();

        var sut = new TestableCameraSimulationService(httpClientFactory.Object, authOptions, simOptions, logger.Object);
        var cts = new CancellationTokenSource();

        var task = sut.PublicExecuteAsync(cts.Token);
        cts.Cancel();

        await task;
    }

    [Fact]
    public async Task EveryFifthMessage_IsChaosEvent()
    {
        // Design guarantee: The service injects a corrupted JSON payload every 5th message (messageCount % 5 == 0)
        var handler = new CaptureHandler { ThrowOnCancel = false };
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var authOptions = Options.Create(new AuthOptions { ApiKey = "test-key" });
        var simOptions = Options.Create(new SimulatorOptions
        {
            RandomSeed = 1,
            Cameras = [new CameraConfig { Id = "CAM-CHAOS", Scenario = "RushHour", IntervalMs = 10 }]
        });
        var logger = new Mock<ILogger<CameraSimulationService>>();

        var sut = new TestableCameraSimulationService(httpClientFactory.Object, authOptions, simOptions, logger.Object);
        var cts = new CancellationTokenSource();

        var task = sut.PublicExecuteAsync(cts.Token);

        await Task.Delay(1500);
        cts.Cancel();

        try { await task; } catch (OperationCanceledException) { }

        Assert.True(handler.Bodies.Count >= 10, $"Expected at least 10 bodies, got {handler.Bodies.Count}");

        for (int i = 0; i < handler.Bodies.Count; i++)
        {
            var envelope = JsonSerializer.Deserialize<EventEnvelope>(handler.Bodies[i], new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var contentType = envelope!.ContentType;
            var isChaos = (i + 1) % 5 == 0;
            Assert.True(
                contentType == (isChaos ? "application/json" : "application/x-protobuf"),
                $"Index {i} (msg {(i + 1)}): expected {(isChaos ? "json" : "protobuf")} but got {contentType}");
        }
    }
}
