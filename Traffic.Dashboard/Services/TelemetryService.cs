using Npgsql;
using Traffic.Core.Models;
using Traffic.Dashboard.Models; // Ensure this matches where you put your ViewModel

namespace Traffic.Dashboard.Services;

public class TelemetryService
{
    private readonly string _connectionString;

    public TelemetryService(IConfiguration config)
    {
        _connectionString = Environment.GetEnvironmentVariable("DB_CONNECTION")
            ?? config.GetConnectionString("TrafficDb")!;
    }

    // Existing method kept for the partial view table
    public async Task<List<VehicleDetection>> GetRecentDetectionsAsync(int limit)
    {
        var list = new List<VehicleDetection>();
        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        await using var cmd = dataSource.CreateCommand(
            "SELECT EventId, CameraId, VehicleType, Confidence, Timestamp FROM VehicleDetections ORDER BY Timestamp DESC LIMIT @limit");

        cmd.Parameters.AddWithValue("limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(new VehicleDetection
            {
                EventId = reader.GetString(0),
                CameraId = reader.GetString(1),
                VehicleType = reader.GetString(2),
                Confidence = reader.GetDouble(3),
                Timestamp = reader.GetDateTime(4)
            });
        }
        return list;
    }

    // New method for your KPI cards and stats
    public async Task<DashboardViewModel> GetDashboardStatsAsync()
    {
        await using var dataSource = NpgsqlDataSource.Create(_connectionString);

        // 1. Get Total Count
        await using var cmdTotal = dataSource.CreateCommand("SELECT COUNT(*) FROM VehicleDetections");
        var total = Convert.ToInt32(await cmdTotal.ExecuteScalarAsync());

        // 2. Get Busiest Camera
        await using var cmdCamera = dataSource.CreateCommand(
            "SELECT CameraId FROM VehicleDetections GROUP BY CameraId ORDER BY COUNT(*) DESC LIMIT 1");
        var busiestCamera = (string?)await cmdCamera.ExecuteScalarAsync() ?? "None";

        // 3. Get Vehicle Type Counts
        var vehicleCounts = new Dictionary<string, int>();
        await using var cmdTypes = dataSource.CreateCommand(
            "SELECT VehicleType, COUNT(*) FROM VehicleDetections GROUP BY VehicleType");

        await using var reader = await cmdTypes.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            vehicleCounts.Add(reader.GetString(0), reader.GetInt32(1));
        }

        // Return the full model
        return new DashboardViewModel
        {
            RecentDetections = await GetRecentDetectionsAsync(10),
            TotalVehicles = total,
            BusiestCamera = busiestCamera,
            VehicleTypeCounts = vehicleCounts
        };
    }
}