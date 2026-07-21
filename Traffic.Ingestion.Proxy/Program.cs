using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Trace;
using Traffic.Core.Interfaces;
using Traffic.Core.Messages;
using Traffic.Core.Validation;
using Traffic.Ingestion.Proxy.Configuration;
using Traffic.Ingestion.Proxy.Services;

var builder = WebApplication.CreateBuilder(args);

// Baked-in defaults (Logging, AllowedHosts only) from the JSON file, then
// environment variables re-added last so docker-compose overrides always win.
builder.Configuration.AddJsonFile("appsettings.Ingestion.Proxy.json", optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables();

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
if (string.IsNullOrWhiteSpace(authOptions?.ApiKey) || authOptions.ApiKey == "REDACTED_CREDENTIAL_6")
{
    throw new InvalidOperationException(
        "Auth:ApiKey must be set to a real secret (set AUTH_API_KEY in .env; the old dev default is rejected).");
}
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

// Rate limiting — fixed window per client IP, 100 requests per minute.
// Partitioned so one noisy client cannot starve other producers.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("Telemetry", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 100,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 5
            }));

    options.OnRejected = async (context, ct) =>
    {
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();

        // Only authenticated callers (valid X-Api-Key) get the durability path.
        // Anonymous requests that overflowed the rate limiter get a plain 429.
        // Precedence: nullable-bool chain evaluated first, then negated, then ??
        // fills if the chain came back null (no User/Identity at all).
        if (!context.HttpContext.User?.Identity?.IsAuthenticated ?? true)
        {
            logger.LogWarning("Rate limit exceeded by unauthenticated caller");
            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.HttpContext.Response.WriteAsJsonAsync(
                new { error = "Rate limit exceeded.", accepted = false }, cancellationToken: ct);
            return;
        }

        // Authenticated request overflow — write to outbox so data is never lost,
        // even under load. The caller still gets a 429 so they know to back off.
        var wroteToOutbox = false;
        try
        {
            context.HttpContext.Request.EnableBuffering();
            using var reader = new StreamReader(context.HttpContext.Request.Body, leaveOpen: true);
            var body = await reader.ReadToEndAsync(ct);
            context.HttpContext.Request.Body.Position = 0;

            var envelope = System.Text.Json.JsonSerializer.Deserialize<EventEnvelope>(body,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            // The overflow path must enforce the same envelope rules as the
            // normal endpoint — otherwise exceeding the rate limit becomes a
            // way to smuggle unvalidated data into the outbox.
            if (envelope != null && !string.IsNullOrWhiteSpace(envelope.IdempotencyKey)
                && EnvelopeValidator.Validate(envelope).IsValid)
            {
                var outbox = context.HttpContext.RequestServices.GetRequiredService<OutboxWriter>();
                await outbox.WriteAsync(envelope);
                wroteToOutbox = true;
                logger.LogWarning("Rate-limited but accepted into outbox: {EventType} ({EventId})",
                    envelope.EventType, envelope.EventId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to capture rate-limited request body");
        }

        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsJsonAsync(
            wroteToOutbox
                ? new { error = "Rate limit exceeded. Request accepted with delay.", accepted = true }
                : new { error = "Rate limit exceeded.", accepted = false },
            cancellationToken: ct);
    };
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

app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

var logger = app.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Ingestion Proxy online, listening on port 5000");

app.Lifetime.ApplicationStopping.Register(() => logger.LogInformation("Ingestion Proxy shutting down gracefully..."));

app.MapPost("/api/v1/telemetry", [Authorize] async (EventEnvelope envelope, OutboxWriter outbox) =>
{
    if (string.IsNullOrWhiteSpace(envelope.IdempotencyKey))
    {
        return Results.BadRequest("Missing required envelope fields");
    }

    var (isValid, error) = EnvelopeValidator.Validate(envelope);
    if (!isValid)
    {
        return Results.BadRequest(error);
    }

    logger.LogInformation("Proxy received envelope {EventType} ({EventId}), writing to outbox", envelope.EventType, envelope.EventId);

    await outbox.WriteAsync(envelope);

    return Results.Accepted();
}).RequireRateLimiting("Telemetry");

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/ready", () => Results.Ok(new { status = "ready" }));

app.Run();

public partial class Program { }
