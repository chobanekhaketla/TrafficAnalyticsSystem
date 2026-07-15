using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry.Trace;
using Traffic.Dashboard.Configuration;
using Traffic.Dashboard.Services;

var builder = WebApplication.CreateBuilder(args);

// Baked-in defaults (Logging, AllowedHosts only) from the JSON file, then
// environment variables re-added last so docker-compose overrides always win.
builder.Configuration.AddJsonFile("appsettings.Dashboard.json", optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables();

// Add configuration binding with validation
builder.Services.Configure<DashboardOptions>(builder.Configuration.GetSection(DashboardOptions.SectionName));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));

builder.Services.AddOptions<DatabaseOptions>().ValidateOnStart();
builder.Services.AddOptions<AuthOptions>().ValidateOnStart();

var dbOptions = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>();
if (dbOptions is null)
{
    throw new InvalidOperationException(
        $"Database:ConnectionString configuration is required (section '{DatabaseOptions.SectionName}' not found or empty).");
}
var connectionString = dbOptions.ConnectionString;

if (string.IsNullOrEmpty(connectionString))
{
    throw new InvalidOperationException(
        "Database:ConnectionString configuration is required.");
}

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));

builder.Services.AddControllersWithViews();
builder.Services.AddScoped<TelemetryService>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Auth/Login";
        options.AccessDeniedPath = "/Auth/Login";
    });

builder.Services.AddAuthorization();

builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddAspNetCoreInstrumentation().AddConsoleExporter());

builder.WebHost.UseSetting("detailedErrors", "true");

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Dashboard}/{action=Index}/{id?}");

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/ready", () => Results.Ok(new { status = "ready" }));

var logger = app.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Dashboard started");

app.Lifetime.ApplicationStopping.Register(() => logger.LogInformation("Dashboard shutting down gracefully..."));

app.Run();

public partial class Program { }
