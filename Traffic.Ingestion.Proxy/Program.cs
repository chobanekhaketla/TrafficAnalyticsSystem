using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using Traffic.Core.Models;

var builder = WebApplication.CreateBuilder(args);

// Force the app to listen on Port 5000 exactly as our simulator expects
builder.WebHost.UseUrls("http://localhost:5000");

var app = builder.Build();

// The single, high-throughput endpoint
app.MapPost("/api/telemetry", (VehicleDetection detection) =>
{
    // For now, we just print it to the console to prove we received it.
    // In the next step, we will rip this console print out and inject RabbitMQ here.
    Console.WriteLine($"[INGESTED] {detection.Timestamp:HH:mm:ss} | {detection.CameraId} caught a {detection.VehicleType} ({detection.Confidence * 100}%) at Line: {detection.TripwireId}");

    // Return a 200 OK fast so the camera can go back to sleep
    return Results.Ok();
});

Console.ForegroundColor = ConsoleColor.Magenta;
Console.WriteLine("=====================================================");
Console.WriteLine("     INGESTION PROXY ONLINE - LISTENING ON 5000      ");
Console.WriteLine("=====================================================");
Console.ResetColor();

app.Run();