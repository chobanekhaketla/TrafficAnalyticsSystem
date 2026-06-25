using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Traffic.Core.Models
{
    public class VehicleDetection
    {
        // Metadata
        public string EventId { get; set; } = string.Empty;
        public string CameraId {  get; set; } = string.Empty;
        public DateTime Timestamp { get; set; }

        // AI Inference Metrics
        public string VehicleType { get; set; } = string.Empty;
        public double Confidence { get; set; }

        // Spatial?Analytics Info
        public BoundingBox BoundingBox { get; set; } = new BoundingBox();
        public string TripwireId { get; set; } = string.Empty;
    }
}
