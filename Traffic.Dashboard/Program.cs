using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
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

var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>();
if (string.IsNullOrWhiteSpace(authOptions?.DashboardPassword))
{
    throw new InvalidOperationException(
        "Auth:DashboardPassword must be set to a real secret (set DASHBOARD_PASSWORD in .env).");
}

// Validate antiforgery tokens on every unsafe (POST/PUT/DELETE) request so the
// login/logout forms' tokens are actually checked.
builder.Services.AddControllersWithViews(options =>
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()));
builder.Services.AddScoped<TelemetryService>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Auth/Login";
        options.AccessDeniedPath = "/Auth/Login";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        // Secure when served over HTTPS (i.e. behind a TLS-terminating proxy);
        // plain HTTP is for local development only — see Spec_sheet §Deployment.
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    });

// Brute-force protection: the login POST allows a handful of attempts per
// client IP per minute; everything else is unlimited.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("Login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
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
app.UseRateLimiter();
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
