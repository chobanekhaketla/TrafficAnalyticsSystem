using System.Threading.Tasks;
using Traffic.AnalyticsEngine.Services; // Add this to see the engine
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

        public Task PublishAsync(VehicleDetection detection)
        {
            // Pass the data straight to the engine brain!
            _analyticsProcessor.ProcessDetection(detection);

            return Task.CompletedTask;
        }
    }
}