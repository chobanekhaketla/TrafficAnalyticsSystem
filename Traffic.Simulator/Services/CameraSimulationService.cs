using System.Net.Http.Json;
using System.Text;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Traffic.Core.Messages;
using Traffic.Core.Models;
using Traffic.Simulator.Configuration;

namespace Traffic.Simulator.Services;

public class CameraSimulationService : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<AuthOptions> _authOptions;
    private readonly IOptions<SimulatorOptions> _simulatorOptions;
    private readonly ILogger<CameraSimulationService> _logger;

    public CameraSimulationService(
        IHttpClientFactory httpClientFactory,
        IOptions<AuthOptions> authOptions,
        IOptions<SimulatorOptions> simulatorOptions,
        ILogger<CameraSimulationService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _authOptions = authOptions;
        _simulatorOptions = simulatorOptions;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Traffic Metrics Radar Simulator initiated");

        var cameras = _simulatorOptions.Value.Cameras;
        var simulationTasks = new Task[cameras.Length];
        for (int i = 0; i < cameras.Length; i++)
        {
            var camera = cameras[i];
            simulationTasks[i] = StartCameraStreamAsync(camera, stoppingToken);
        }

        await Task.WhenAll(simulationTasks);

        _logger.LogInformation("All camera streams disconnected");
    }

    private async Task StartCameraStreamAsync(CameraConfig camera, CancellationToken token)
    {
        var random = new Random(_simulatorOptions.Value.RandomSeed + camera.Id.GetHashCode());
        string correlationId = Guid.NewGuid().ToString();
        int messageCount = 0;

        Func<Random, string, VehicleDetection> generator = camera.Scenario switch
        {
            "RushHour" => ScenarioGenerators.GenerateRushHour,
            "Highway" => ScenarioGenerators.GenerateHighway,
            "QuietRoad" => ScenarioGenerators.GenerateQuietRoad,
            _ => throw new InvalidOperationException($"Unknown scenario '{camera.Scenario}' for camera {camera.Id}")
        };

        _logger.LogInformation("Camera {CameraId} starting with scenario {Scenario}, interval {Interval}ms",
            camera.Id, camera.Scenario, camera.IntervalMs);

        var client = _httpClientFactory.CreateClient("IngestionProxy");

        while (!token.IsCancellationRequested)
        {
            try
            {
                messageCount++;
                EventEnvelope envelope;
                string vehicleTypeLabel = "";

                if (messageCount % 5 == 0)
                {
                    string corruptedJson = "{ \"AnomalousGlitchEvent\": true, \"HardwareNodeState\": \"Degraded\", \"RawBufferDump\": [1,0,1,1,0] }";
                    envelope = new EventEnvelope
                    {
                        EventType = "VehicleDetected.v1",
                        EventId = Guid.NewGuid().ToString(),
                        IdempotencyKey = Guid.NewGuid().ToString(),
                        ProducerId = "simulator",
                        CorrelationId = correlationId,
                        SchemaVersion = 1,
                        OccurredAt = DateTime.UtcNow,
                        Payload = Encoding.UTF8.GetBytes(corruptedJson),
                        ContentType = "application/json"
                    };
                    _logger.LogWarning("Camera {CameraId} injected corrupted payload (chaos event)", camera.Id);
                }
                else
                {
                    var detection = generator(random, camera.Id);
                    vehicleTypeLabel = detection.VehicleType.ToString();

                    envelope = new EventEnvelope
                    {
                        EventType = "VehicleDetected.v1",
                        EventId = detection.EventId,
                        IdempotencyKey = Guid.NewGuid().ToString(),
                        ProducerId = "simulator",
                        CorrelationId = correlationId,
                        SchemaVersion = 1,
                        OccurredAt = detection.Timestamp.ToDateTime(),
                        Payload = detection.ToByteArray(),
                        ContentType = "application/x-protobuf"
                    };
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/telemetry")
                {
                    Content = JsonContent.Create(envelope)
                };
                request.Headers.Add("X-Api-Key", _authOptions.Value.ApiKey);
                var response = await client.SendAsync(request, token);

                if (response.IsSuccessStatusCode && messageCount % 5 != 0)
                {
                    _logger.LogInformation("Camera {CameraId} sent {VehicleType}", camera.Id, vehicleTypeLabel);
                }
                else if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError("Camera {CameraId} HTTP error: {StatusCode}", camera.Id, response.StatusCode);
                }

                int variance = random.Next(-150, 150);
                int sleepTime = Math.Max(100, camera.IntervalMs + variance);
                await Task.Delay(sleepTime, token);
            }
            catch (HttpRequestException) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning("Camera {CameraId} ingestion proxy offline, retrying...", camera.Id);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error on camera {CameraId}", camera.Id);
            }
        }
    }
}
