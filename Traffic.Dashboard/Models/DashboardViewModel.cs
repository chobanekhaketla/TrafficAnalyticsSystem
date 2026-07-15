namespace Traffic.Dashboard.Models;

public class DashboardViewModel
{
    // The list of detections for your table
    public IEnumerable<DetectionRow> RecentDetections { get; set; } = new List<DetectionRow>();

    // The metric cards data
    public int TotalDetections { get; set; }

    public string BusiestCamera { get; set; } = "None";

    // Key = Vehicle Type (e.g., "Car"), Value = Count (e.g., 150)
    public Dictionary<string, int> VehicleTypeCounts { get; set; } = new();

    // Key = ProducerId / source (e.g., "simulator"), Value = Count
    public Dictionary<string, int> SourceCounts { get; set; } = new();
}