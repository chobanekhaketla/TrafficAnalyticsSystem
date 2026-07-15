using Microsoft.Extensions.Options;
using Npgsql;
using Traffic.SchemaRegistry.Configuration;
using Traffic.SchemaRegistry.Models;
using Traffic.SchemaRegistry.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<SchemaRegistryOptions>(builder.Configuration.GetSection(SchemaRegistryOptions.SectionName));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));

builder.Services.AddOptions<SchemaRegistryOptions>().ValidateOnStart();
builder.Services.AddOptions<DatabaseOptions>().ValidateOnStart();

var dbOptions = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>();
if (dbOptions is null)
{
    throw new InvalidOperationException(
        $"Database:ConnectionString configuration is required (section '{DatabaseOptions.SectionName}' not found or empty).");
}
var connectionString = dbOptions.ConnectionString;

if (string.IsNullOrEmpty(connectionString))
{
    throw new InvalidOperationException("Database:ConnectionString configuration is required.");
}

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<SchemaRepository>();

var schemaOptions = builder.Configuration.GetSection(SchemaRegistryOptions.SectionName).Get<SchemaRegistryOptions>()!;
builder.WebHost.UseUrls($"http://0.0.0.0:{schemaOptions.Port}");

var app = builder.Build();

// Seed known schemas at startup
using (var scope = app.Services.CreateScope())
{
    var repo = scope.ServiceProvider.GetRequiredService<SchemaRepository>();
    await repo.TryRegisterAsync("VehicleDetected.v1", 1, "protobuf: traffic.core.v1.VehicleDetection");
}

app.MapPost("/api/v1/schemas", async (RegisterSchemaRequest request, SchemaRepository repo) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Version < 1 || string.IsNullOrWhiteSpace(request.SchemaText))
    {
        return Results.BadRequest(new { error = "Name, version (>=1), and schemaText are required" });
    }

    bool registered = await repo.TryRegisterAsync(request.Name, request.Version, request.SchemaText);
    if (!registered)
    {
        return Results.Conflict(new { error = $"Schema '{request.Name}' version {request.Version} already exists" });
    }

    return Results.Created($"/api/v1/schemas/{request.Name}/versions/{request.Version}", new { name = request.Name, version = request.Version });
});

app.MapGet("/api/v1/schemas/{name}/versions/{version:int}/compatibility", async (string name, int version, SchemaRepository repo) =>
{
    bool compatible = await repo.IsRegisteredAsync(name, version);
    return Results.Ok(new { name, version, compatible });
});

app.MapGet("/api/v1/schemas/{name}/versions", async (string name, SchemaRepository repo) =>
{
    var versions = await repo.ListVersionsAsync(name);
    return Results.Ok(versions);
});

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/ready", () => Results.Ok(new { status = "ready" }));

var logger = app.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Schema Registry online, listening on port {Port}", schemaOptions.Port);

await app.RunAsync();

public partial class Program { }
