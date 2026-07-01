using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Traffic.AnalyticsEngine.Services;
// NOTE: If your VehicleAnalyticsProcessor is in a different folder/namespace, 
// you might need to add its using directive here (e.g., using Traffic.AnalyticsEngine;)

Console.WriteLine("=============================================");
Console.WriteLine("        TRAFFIC ANALYTICS ENGINE             ");
Console.WriteLine("        Connecting to RabbitMQ...            ");
Console.WriteLine("=============================================");

// 1. Create the Host builder that manages application lifecycle, logging, and DI
var builder = Host.CreateApplicationBuilder(args);

// 2. Register your thread-safe processing engine as a Singleton
builder.Services.AddSingleton<VehicleAnalyticsProcessor>();

// 3. Register your asynchronous RabbitMQ consumer as a background worker thread
builder.Services.AddHostedService<RabbitMqTelemetryConsumer>();

// 4. Build the application host and run it asynchronously
var host = builder.Build();
await host.RunAsync();