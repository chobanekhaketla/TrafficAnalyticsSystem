using System;
using System.Threading.Tasks;
using Traffic.Core.Interfaces;
using Traffic.Core.Models;

namespace Traffic.Ingestion.Proxy.Services
{
    public class LocalTelemetryPublisher : ITelemetryPublisher
    {
        public Task PublishAsync(VehicleDetection detection)
        {
            Console.WriteLine($"[QUEUE MOCK] Ingested Event {detection.EventId} from {detection.CameraId} | Type: {detection.VehicleType}");
            return Task.CompletedTask;
        }
    }
}