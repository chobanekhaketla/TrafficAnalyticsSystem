using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading; // Added for Interlocked atomic counters
using Traffic.Core.Models;

namespace Traffic.Analytics.Engine.Services
{
    public class VehicleAnalyticsProcessor
    {
        // Global system counters
        private int _totalSystemThroughput = 0;
        private readonly ConcurrentDictionary<string, int> _vehicleTypeCounts = new();
        private readonly ConcurrentDictionary<string, int> _cameraThroughputCounts = new();
        private readonly ConcurrentDictionary<string, (int Minute, int Count)> _cameraFlowRates = new();

        // THE LOCK TOKEN: Prevents multiple threads from drawing to the screen at the same time
        private readonly object _consoleLock = new();

        public VehicleAnalyticsProcessor()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.Clear();
            Console.CursorVisible = false;
        }

        public void ProcessDetection(VehicleDetection detection)
        {
            // 1. Increment Total System Volume Atomically across threads
            Interlocked.Increment(ref _totalSystemThroughput);

            // 2. Update Per-Camera & Vehicle Mix Counts safely
            _cameraThroughputCounts.AddOrUpdate(detection.CameraId, 1, (_, count) => count + 1);
            _vehicleTypeCounts.AddOrUpdate(detection.VehicleType, 1, (_, count) => count + 1);

            // 3. Calculate Live Flow Rate
            int currentMinute = detection.Timestamp.Minute;
            var flow = _cameraFlowRates.AddOrUpdate(detection.CameraId,
                (currentMinute, 1),
                (_, currentFlow) => currentFlow.Minute != currentMinute ? (currentMinute, 1) : (currentFlow.Minute, currentFlow.Count + 1));

            // 4. Determine Busiest Node
            var busiestCamera = _cameraThroughputCounts
                .OrderByDescending(kvp => kvp.Value)
                .FirstOrDefault();

            // 5. CRITICAL LOCK: Only allow one thread at a time to render the dashboard layout
            lock (_consoleLock)
            {
                PrintStaticDashboard(detection, flow.Count, busiestCamera);
            }
        }

        private void PrintStaticDashboard(VehicleDetection detection, int liveFlowRate, System.Collections.Generic.KeyValuePair<string, int> busiest)
        {
            // Rewind the cursor smoothly to the top left corner without clearing
            Console.SetCursorPosition(0, 0);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("=====================================================");
            Console.WriteLine("             LIVE TRAFFIC METRICS RADAR             ");
            Console.WriteLine("=====================================================");
            Console.ResetColor();

            // Displaying the absolute latest event processed (with padding to cleanly erase old strings)
            Console.WriteLine($"[LATEST DETECTED] Node: {detection.CameraId,-20} | Type: {detection.VehicleType,-10}");
            Console.WriteLine(new string('-', 53));

            // Throughput & Flow Rate
            Console.WriteLine($"Total System Volume : {_totalSystemThroughput,-5} vehicles");
            Console.WriteLine($"Node Total Volume   : {_cameraThroughputCounts[detection.CameraId],-5} vehicles");
            Console.WriteLine($"Current Flow Rate   : {liveFlowRate,-5} Vehicles/Min (VPM)");

            // Traffic Mix Breakdown
            Console.WriteLine("\nTraffic Mix Distribution:");
            foreach (var kvp in _vehicleTypeCounts)
            {
                double percentage = ((double)kvp.Value / _totalSystemThroughput) * 100;
                Console.WriteLine($"  ▪ {kvp.Key,-12} : {percentage,6:F1}% ({kvp.Value} total)   ");
            }

            // Safety padding row to overwrite any stray text blocks
            Console.WriteLine(new string(' ', 53));

            // System Highlights
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"👑 Busiest Node     : {busiest.Key,-20} ({busiest.Value} handled) ");
            Console.ResetColor();

            Console.WriteLine("=====================================================");
        }
    }
}