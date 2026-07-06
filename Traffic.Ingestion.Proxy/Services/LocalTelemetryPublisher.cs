using System;
using System.Text.Json; // 🛠️ Added for local deserialization
using System.Threading.Tasks;
using Traffic.Analytics.Engine.Services;
using Traffic.Core.Interfaces;
using Traffic.Core.Models;

namespace Traffic.Ingestion.Proxy.Services
{
    public class LocalTelemetryPublisher : ITelemetryPublisher
    {
        private readonly VehicleAnalyticsProcessor _analyticsProcessor;

        // Constructor injection: ASP.NET Core will automatically pass the engine here
        public LocalTelemetryPublisher(VehicleAnalyticsProcessor analyticsProcessor)
        {
            _analyticsProcessor = analyticsProcessor;
        }

        // 🔄 MODIFIED: Updated signature to accept string payload to match the interface contract
        public Task PublishAsync(string jsonPayload)
        {
            try
            {
                // Convert the raw text into the expected model right here on the local track
                var detection = JsonSerializer.Deserialize<VehicleDetection>(jsonPayload);

                if (detection != null)
                {
                    // Pass the data straight to the engine brain!
                    _analyticsProcessor.ProcessDetection(detection);
                }
            }
            catch (JsonException ex)
            {
                // Since this bypass track skips RabbitMQ entirely, we catch the poison payload 
                // here locally so it doesn't crash your proxy process.
                Console.ForegroundColor = ConsoleColor.DarkRed;
                Console.WriteLine($"\n[{DateTime.Now:HH:mm:ss}] ⚠️ [LOCAL BYPASS PIPELINE ERROR] {ex.Message}");
                Console.WriteLine("[LOCAL BYPASS] Corrupted payload dropped (No RabbitMQ/DLQ active on local track).");
                Console.ResetColor();
            }

            return Task.CompletedTask;
        }
    }
}