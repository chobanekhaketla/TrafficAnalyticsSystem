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

    public async Task<List<DetectionRow>> GetRecentDetectionsAsync(int limit)
    {
        var list = new List<DetectionRow>();
        await using var cmd = _dataSource.CreateCommand(
            "SELECT CameraId, VehicleType, Confidence, Timestamp, ProducerId FROM VehicleDetections ORDER BY Timestamp DESC LIMIT @limit");

        cmd.Parameters.AddWithValue("limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(new DetectionRow
            {
                CameraId = reader.GetString(0),
                VehicleType = System.Enum.Parse<VehicleType>(reader.GetString(1)),
                Confidence = reader.GetDouble(2),
                Timestamp = Timestamp.FromDateTime(
                    DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)),
                ProducerId = reader.GetString(4)
            });
        }
        return list;
    }

    public async Task<Dictionary<string, int>> GetDetectionCountsBySourceAsync()
    {
        var counts = new Dictionary<string, int>();
        await using var cmd = _dataSource.CreateCommand(
            "SELECT ProducerId, COUNT(*) FROM VehicleDetections GROUP BY ProducerId ORDER BY COUNT(*) DESC");

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            counts.Add(reader.GetString(0), (int)reader.GetInt64(1));
        }
        return counts;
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
            VehicleTypeCounts = sightingCountsByType,
            SourceCounts = await GetDetectionCountsBySourceAsync()
        };
    }
}
