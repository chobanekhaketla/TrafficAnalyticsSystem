using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using Traffic.AnalyticsEngine.Services;
using Traffic.Core.Interfaces;
using Traffic.Core.Models;
using Traffic.Ingestion.Proxy.Services;

var builder = WebApplication.CreateBuilder(args);

// Force the app to listen on Port 5000 exactly as our simulator expects and register service
builder.Services.AddSingleton<VehicleAnalyticsProcessor>();
builder.Services.AddSingleton<ITelemetryPublisher, RabbitMqTelemetryPublisher>();

builder.WebHost.UseUrls("http://localhost:5000");

var app = builder.Build();

Console.ForegroundColor = ConsoleColor.Magenta;
Console.WriteLine("=====================================================");
Console.WriteLine("     INGESTION PROXY ONLINE - LISTENING ON 5000      ");
Console.WriteLine("=====================================================");
Console.ResetColor();

// CHANGE 3: Inject 'ITelemetryPublisher publisher' into the parameter list and call it
app.MapPost("/api/telemetry", async (VehicleDetection detection, ITelemetryPublisher publisher) =>
{
    // 👇 ADD THIS LINE HERE TO MAKE LOGS FLY
    Console.WriteLine($"[PROXY RECEIVE] 🚗 Incoming {detection.VehicleType} from {detection.CameraId}!");

    await publisher.PublishAsync(detection);
    return Results.Accepted();
});

app.Run();