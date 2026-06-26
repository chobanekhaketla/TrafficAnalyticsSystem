using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Traffic.Core.Models;

namespace Traffic.Simulator
{
    internal class Program
    {
        private static readonly HttpClient HttpClient = new()
        {
            BaseAddress = new Uri("http://localhost:5000/")
        };

        private static async Task Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("=====================================================");
            Console.WriteLine("     TRAFFIC METRICS RADAR SIMULATOR INITIATED       ");
            Console.WriteLine("=====================================================");
            Console.ResetColor();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (sender, eventArgs) =>
            {
                Console.WriteLine("\n[SYSTEM] Graceful shutdown initiated...");
                eventArgs.Cancel = true;
                cts.Cancel();
            };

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
                simulationTasks[i] = Task.Run(() => StartCameraStreamAsync(camera.Id, camera.IntervalMs, cts.Token));
            }

            await Task.WhenAll(simulationTasks);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[SYSTEM] All camera streams cleanly disconnected. Goodbye.");
            Console.ResetColor();
        }

        private static async Task StartCameraStreamAsync(string cameraId, int baseInterval, CancellationToken token)
        {
            var random = new Random();
            string[] vehicleTypes = { "car", "truck", "motorcycle", "bus" };
            string[] tripwires = { "Line_Northbound_Entry", "Line_Southbound_Exit", "Lane_01_Cross" };

            Console.WriteLine($"[LAUNCH] Node {cameraId} spinning up target loop baseline: {baseInterval}ms");

            while (!token.IsCancellationRequested)
            {
                try
                {
                    var detection = new VehicleDetection
                    {
                        EventId = Guid.NewGuid().ToString()[..8].ToUpper(),
                        CameraId = cameraId,
                        Timestamp = DateTime.UtcNow,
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

                    HttpResponseMessage response = await HttpClient.PostAsJsonAsync("api/telemetry", detection, token);

                    if (response.IsSuccessStatusCode)
                    {
                        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 🟢 Node {cameraId} -> Passed {detection.VehicleType} ({detection.Confidence * 100}%)");
                    }
                    else
                    {
                        Console.ForegroundColor = ConsoleColor.Red;
                        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 🛑 Node {cameraId} Error: HTTP Server returned code {response.StatusCode}");
                        Console.ResetColor();
                    }

                    // Moved safely inside the try block
                    int variance = random.Next(-150, 150);
                    int sleepTime = Math.Max(100, baseInterval + variance);
                    await Task.Delay(sleepTime, token);
                }
                catch (HttpRequestException)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] (WARNING) Node {cameraId} -> Ingestion Proxy offline. Retrying...");
                    Console.ResetColor();
                }
                catch (OperationCanceledException)
                {
                    // Cleanly catches the Task.Delay cancellation on Ctrl+C
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] (WARNING) Unexpected Error on {cameraId}: {ex.Message}");
                }
            }
        }
    }
}