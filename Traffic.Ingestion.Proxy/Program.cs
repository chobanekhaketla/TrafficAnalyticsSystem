using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Text.Json; // 🛠️ Required for JsonElement
using Traffic.Analytics.Engine.Services;
using Traffic.Core.Interfaces;
using Traffic.Core.Models;
using Traffic.Ingestion.Proxy.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Ingestion.Proxy.json", optional: true, reloadOnChange: true);

// Force the app to listen on Port 5000 exactly as our simulator expects and register service
builder.Services.AddSingleton<VehicleAnalyticsProcessor>();
builder.Services.AddSingleton<ITelemetryPublisher, RabbitMqTelemetryPublisher>();

builder.WebHost.UseUrls("http://0.0.0.0:5000");

var app = builder.Build();

Console.ForegroundColor = ConsoleColor.Magenta;
Console.WriteLine("=====================================================");
Console.WriteLine("      INGESTION PROXY ONLINE - LISTENING ON 5000      ");
Console.WriteLine("=====================================================");
Console.ResetColor();

// 🔄 Ensure the first parameter is 'JsonElement rawPayload'
app.MapPost("/api/telemetry", async (JsonElement rawPayload, ITelemetryPublisher publisher) =>
{
    // 1. Extract the raw string text from the JSON element
    string jsonString = rawPayload.GetRawText();

    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 🌀 [PROXY RECEIVE] Intercepted raw string. Forwarding downstream...");
    Console.ResetColor();

    // 2. 🚨 FIX: Pass 'jsonString' here. Do NOT pass a 'detection' object.
    await publisher.PublishAsync(jsonString);

    return Results.Accepted();
});

app.Run();