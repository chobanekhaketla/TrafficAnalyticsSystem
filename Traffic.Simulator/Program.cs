using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Traffic.Simulator.Configuration;
using Traffic.Simulator.Services;

var host = Host.CreateDefaultBuilder(args)
    .ConfigureServices((context, services) =>
    {
        services.Configure<SimulatorOptions>(context.Configuration.GetSection(SimulatorOptions.SectionName));
        services.Configure<IngestionProxyOptions>(context.Configuration.GetSection(IngestionProxyOptions.SectionName));
        services.Configure<AuthOptions>(context.Configuration.GetSection(AuthOptions.SectionName));

        services.AddOptions<SimulatorOptions>().ValidateOnStart();
        services.AddOptions<IngestionProxyOptions>().ValidateOnStart();
        services.AddOptions<AuthOptions>().ValidateOnStart();

        var proxyOptions = new IngestionProxyOptions();
        context.Configuration.GetSection(IngestionProxyOptions.SectionName).Bind(proxyOptions);
        services.AddHttpClient("IngestionProxy", client =>
        {
            client.BaseAddress = new Uri(proxyOptions.BaseUrl);
        });

        services.AddHostedService<CameraSimulationService>();
    })
    .ConfigureLogging(logging =>
    {
        logging.AddConsole();
    })
    .Build();

var logger = host.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Simulator starting...");

await host.RunAsync();
