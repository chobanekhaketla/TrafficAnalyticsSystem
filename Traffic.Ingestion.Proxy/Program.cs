using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Trace;
using Traffic.Core.Interfaces;
using Traffic.Core.Messages;
using Traffic.Ingestion.Proxy.Configuration;
using Traffic.Ingestion.Proxy.Services;

var builder = WebApplication.CreateBuilder(args);

// OpenTelemetry tracing
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddAspNetCoreInstrumentation()
        .AddConsoleExporter());

// Add configuration binding with validation
builder.Services.Configure<IngestionProxyOptions>(builder.Configuration.GetSection(IngestionProxyOptions.SectionName));
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));

// Validate options on startup
builder.Services.AddOptions<IngestionProxyOptions>().ValidateOnStart();
builder.Services.AddOptions<RabbitMqOptions>().ValidateOnStart();
builder.Services.AddOptions<DatabaseOptions>().ValidateOnStart();
builder.Services.AddOptions<AuthOptions>().ValidateOnStart();

// Read connection string from options (no hardcoded fallback)
var dbOptions = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>()!;
var connectionString = dbOptions.ConnectionString;

if (string.IsNullOrEmpty(connectionString))
{
    throw new InvalidOperationException(
        "Database:ConnectionString configuration is required.");
}

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));

var schemaRegistryUrl = builder.Configuration.GetValue<string>("SchemaRegistry:BaseUrl")
    ?? throw new InvalidOperationException("SchemaRegistry:BaseUrl configuration is required.");

builder.Services.AddHttpClient<Traffic.Core.Clients.ISchemaRegistryClient, Traffic.Core.Clients.SchemaRegistryClient>(client =>
{
    client.BaseAddress = new Uri(schemaRegistryUrl);
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddSingleton<ITelemetryPublisher, RabbitMqTelemetryPublisher>();
builder.Services.AddSingleton<OutboxWriter>();
builder.Services.AddHostedService<OutboxRelayService>();

var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>()!;
builder.Services.AddAuthentication(ApiKeyAuthenticationHandler.ApiKeyHeaderName)
    .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationHandler.ApiKeyHeaderName, options => options.ApiKey = authOptions.ApiKey);

builder.Services.AddAuthorization();

// CORS — allow the dashboard origin
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowDashboard", policy =>
        policy.WithOrigins("http://localhost:5158", "http://localhost:8080", "http://dashboard:8080")
              .AllowAnyHeader()
              .AllowAnyMethod());
});

// Rate limiting — fixed window per client IP, 100 requests per minute
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("Telemetry", config =>
    {
        config.PermitLimit = 100;
        config.Window = TimeSpan.FromMinutes(1);
        config.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
        config.QueueLimit = 5;
    });
});

// Swagger / OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.WebHost.UseUrls("http://0.0.0.0:5000");

var app = builder.Build();

// Exception handling
app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new { error = "An internal error occurred." });
    });
});

app.UseCors("AllowDashboard");

// Swagger UI (available in all environments for dev convenience)
app.UseSwagger();
app.UseSwaggerUI();

app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

var logger = app.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Ingestion Proxy online, listening on port 5000");

app.Lifetime.ApplicationStopping.Register(() => logger.LogInformation("Ingestion Proxy shutting down gracefully..."));

app.MapPost("/api/v1/telemetry", [Authorize] async (EventEnvelope envelope, OutboxWriter outbox) =>
{
    if (string.IsNullOrWhiteSpace(envelope.IdempotencyKey) || envelope.Payload == null || envelope.Payload.Length == 0)
    {
        return Results.BadRequest("Missing required envelope fields");
    }

    logger.LogInformation("Proxy received envelope {EventType} ({EventId}), writing to outbox", envelope.EventType, envelope.EventId);

    await outbox.WriteAsync(envelope);

    return Results.Accepted();
}).RequireRateLimiting("Telemetry");

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/ready", () => Results.Ok(new { status = "ready" }));

app.Run();
