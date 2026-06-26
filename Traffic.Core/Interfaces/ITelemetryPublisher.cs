using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Traffic.Core.Models;

namespace Traffic.Core.Interfaces
{
    public interface ITelemetryPublisher
    {
        Task PublishAsync(VehicleDetection detection);
    }
}
