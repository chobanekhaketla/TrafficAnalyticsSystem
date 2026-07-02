using System;
using System.Threading.Tasks;

namespace Traffic.Core.Interfaces
{
    public interface ITelemetryPublisher
    {
        // 🔄 changed from VehicleDetection to string
        Task PublishAsync(string jsonPayload);
    }
}