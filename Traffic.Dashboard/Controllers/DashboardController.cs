using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Traffic.Dashboard.Services;

namespace Traffic.Dashboard.Controllers;

[Authorize]
public class DashboardController : Controller
{
    private readonly TelemetryService _telemetryService;

    public DashboardController(TelemetryService telemetryService)
    {
        _telemetryService = telemetryService;
    }

    // GET: /Dashboard/Index
    // This loads the initial page with the full metrics and table data.
    public async Task<IActionResult> Index()
    {
        var model = await _telemetryService.GetDashboardStatsAsync();
        return View(model);
    }

    // GET: /Dashboard/GetDashboardContent
    // This is the endpoint called by HTMX every 2 seconds.
    // It returns the combined partial view (_DashboardContent) 
    // which includes BOTH the KPI cards and the Table.
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetDashboardContent()
    {
        // We fetch the FULL stats (which includes the latest list of detections)
        var model = await _telemetryService.GetDashboardStatsAsync();

        // Return the combined partial view
        return PartialView("_DashboardContent", model);
    }
}