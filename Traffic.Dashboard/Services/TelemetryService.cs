using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using Npgsql;
using Traffic.Core.Models;
using Traffic.Dashboard.Models;

namespace Traffic.Dashboard.Services;

public class TelemetryService
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<TelemetryService> _logger;

    public TelemetryService(NpgsqlDataSource dataSource, ILogger<TelemetryService> logger)
    {
        _dataSource = dataSource;
        _logger = logger;
    }

    public async Task<List<VehicleDetection>> GetRecentDetectionsAsync(int limit)
    {
        var list = new List<VehicleDetection>();
        await using var cmd = _dataSource.CreateCommand(
            "SELECT EventId, CameraId, VehicleType, Confidence, Timestamp FROM VehicleDetections ORDER BY Timestamp DESC LIMIT @limit");

        cmd.Parameters.AddWithValue("limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(new VehicleDetection
            {
                EventId = reader.GetString(0),
                CameraId = reader.GetString(1),
                VehicleType = System.Enum.Parse<VehicleType>(reader.GetString(2)),
                Confidence = reader.GetDouble(3),
                Timestamp = Timestamp.FromDateTime(
                    DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc))
            });
        }
        return list;
    }

    public async Task<DashboardViewModel> GetDashboardStatsAsync()
    {
        await using var cmdTotal = _dataSource.CreateCommand("SELECT COUNT(*) FROM VehicleDetections");
        var total = Convert.ToInt32(await cmdTotal.ExecuteScalarAsync());

        await using var cmdCamera = _dataSource.CreateCommand(
            "SELECT CameraId FROM VehicleDetections GROUP BY CameraId ORDER BY COUNT(*) DESC LIMIT 1");
        var busiestCamera = (string?)await cmdCamera.ExecuteScalarAsync() ?? "None";

        var sightingCountsByType = new Dictionary<string, int>();
        await using var cmdTypes = _dataSource.CreateCommand(
            "SELECT VehicleType, COUNT(*) FROM VehicleDetections GROUP BY VehicleType");

        await using var reader = await cmdTypes.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            sightingCountsByType.Add(reader.GetString(0), reader.GetInt32(1));
        }

        return new DashboardViewModel
        {
            RecentDetections = await GetRecentDetectionsAsync(10),
            TotalDetections = total,
            BusiestCamera = busiestCamera,
            VehicleTypeCounts = sightingCountsByType
        };
    }
}
