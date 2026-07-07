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

        var activeCameras = new[]
        {
            new { Id = "CAM-JHB-RISSICK-01", Type = "Highway", IntervalMs = 800 },
            new { Id = "CAM-JHB-ALICELN-02", Type = "Business", IntervalMs = 1500 },
            new { Id = "CAM-JHB-SUBURB-03",  Type = "Suburban", IntervalMs = 4000 }
        };

        var simulationTasks = new Task[activeCameras.Length];
        for (int i = 0; i < activeCameras.Length; i++)
        {
            var camera = activeCameras[i];
            simulationTasks[i] = StartCameraStreamAsync(camera.Id, camera.IntervalMs, stoppingToken);
        }

        await Task.WhenAll(simulationTasks);

        _logger.LogInformation("All camera streams disconnected");
    }

    private async Task StartCameraStreamAsync(string cameraId, int baseInterval, CancellationToken token)
    {
        var random = new Random(_simulatorOptions.Value.RandomSeed);
        Traffic.Core.Models.VehicleType[] vehicleTypes =
        [
            Traffic.Core.Models.VehicleType.Car,
            Traffic.Core.Models.VehicleType.Truck,
            Traffic.Core.Models.VehicleType.Motorcycle,
            Traffic.Core.Models.VehicleType.Bus
        ];
        string[] tripwires = { "Line_Northbound_Entry", "Line_Southbound_Exit", "Lane_01_Cross" };
        string correlationId = Guid.NewGuid().ToString();
        int messageCount = 0;

        _logger.LogInformation("Camera {CameraId} starting with interval {Interval}ms", cameraId, baseInterval);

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
                    _logger.LogWarning("Camera {CameraId} injected corrupted payload (chaos event)", cameraId);
                }
                else
                {
                    var detection = new VehicleDetection
                    {
                        EventId = Guid.NewGuid().ToString()[..8].ToUpper(),
                        CameraId = cameraId,
                        Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
                        VehicleType = vehicleTypes[random.Next(vehicleTypes.Length)],
                        Confidence = Math.Round(random.NextDouble() * (0.99 - 0.55) + 0.55, 2),
                        TripwireId = tripwires[random.Next(tripwires.Length)],
                        BoundingBox = new BoundingBox
                        {
                            X = random.Next(0, 1920),
                            Y = random.Next(0, 1080),
                            Width = random.Next(50, 300),
                            Height = random.Next(50, 300)
                        }
                    };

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

                var client = _httpClientFactory.CreateClient("IngestionProxy");
                using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/telemetry")
                {
                    Content = JsonContent.Create(envelope)
                };
                request.Headers.Add("X-Api-Key", _authOptions.Value.ApiKey);
                var response = await client.SendAsync(request, token);

                if (response.IsSuccessStatusCode && messageCount % 5 != 0)
                {
                    _logger.LogInformation("Camera {CameraId} sent {VehicleType}", cameraId, vehicleTypeLabel);
                }
                else if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError("Camera {CameraId} HTTP error: {StatusCode}", cameraId, response.StatusCode);
                }

                int variance = random.Next(-150, 150);
                int sleepTime = Math.Max(100, baseInterval + variance);
                await Task.Delay(sleepTime, token);
            }
            catch (HttpRequestException)
            {
                _logger.LogWarning("Camera {CameraId} ingestion proxy offline, retrying...", cameraId);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error on camera {CameraId}", cameraId);
            }
        }
    }
}
