using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry.Trace;
using RabbitMQ.Client;
using Traffic.Analytics.Engine.Configuration;
using Traffic.Analytics.Engine.Services;

var builder = WebApplication.CreateBuilder(args);

// Baked-in defaults from the JSON file, then environment variables re-added
// last so docker-compose overrides always win over the image's defaults.
builder.Configuration.AddJsonFile("appsettings.Analytics.Engine.json", optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables();

// OpenTelemetry tracing
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddAspNetCoreInstrumentation()
        .AddSource("Traffic.Analytics.Engine")
        .AddConsoleExporter());

// Add configuration binding with validation
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<AnalyticsEngineOptions>(builder.Configuration.GetSection(AnalyticsEngineOptions.SectionName));
builder.Services.Configure<RetryOptions>(builder.Configuration.GetSection(RetryOptions.SectionName));

// Validate options on startup
builder.Services.AddOptions<DatabaseOptions>().ValidateOnStart();
builder.Services.AddOptions<RabbitMqOptions>().ValidateOnStart();
builder.Services.AddOptions<AnalyticsEngineOptions>().ValidateOnStart();
builder.Services.AddOptions<RetryOptions>().ValidateOnStart();

// Read connection string from options (no hardcoded fallback)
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

var rabbitMqOptions = builder.Configuration.GetSection(RabbitMqOptions.SectionName).Get<RabbitMqOptions>()!;
var rabbitMqHost = rabbitMqOptions.Host;

var schemaRegistryUrl = builder.Configuration.GetValue<string>("SchemaRegistry:BaseUrl")
    ?? throw new InvalidOperationException("SchemaRegistry:BaseUrl configuration is required.");

builder.Services.AddHttpClient<Traffic.Core.Clients.ISchemaRegistryClient, Traffic.Core.Clients.SchemaRegistryClient>(client =>
{
    client.BaseAddress = new Uri(schemaRegistryUrl);
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<IConnectionFactory>(new ConnectionFactory
{
    HostName = rabbitMqHost,
    Port = rabbitMqOptions.Port,
    UserName = rabbitMqOptions.Username,
    Password = rabbitMqOptions.Password
});
builder.Services.AddHostedService<TelemetryConsumerService>();

var engineOptions = builder.Configuration.GetSection(AnalyticsEngineOptions.SectionName).Get<AnalyticsEngineOptions>()!;
builder.WebHost.UseUrls($"http://0.0.0.0:{engineOptions.HealthPort}");

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/ready", () => Results.Ok(new { status = "ready" }));

var logger = app.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Analytics Engine started on port {Port}", engineOptions.HealthPort);

await app.RunAsync();

public partial class Program { }
