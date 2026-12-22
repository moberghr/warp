using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Effects;
using Warp.Worker;

namespace Warp.FaultSuite.Processes;

/// <summary>
/// The worker role: one Warp server in this process, on the suite's timings, until it is stopped (SIGTERM) or
/// killed. Its log goes to stdout, which the controller keeps per process.
/// </summary>
public static class WorkerHost
{
    public static async Task RunAsync(WorkerOptions options)
    {
        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddSimpleConsole(console =>
                {
                    console.SingleLine = true;
                    console.UseUtcTimestamp = true;
                    console.TimestampFormat = "HH:mm:ss.fff ";
                });
                logging.SetMinimumLevel(LogLevel.Warning);
                logging.AddFilter("Warp", LogLevel.Information);

                // The line a run taken over while its handler ran ends with (scenario 3 reads it).
                logging.AddFilter("Warp.Worker.RunningJobMonitor", LogLevel.Debug);
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton(new EffectStore(options.EffectsPath));
                services.AddSingleton(new Gate(options.GatePath));
                options.Extras?.Apply(services, options);
                services.AddDbContext<FaultContext>(db => db.UseSuiteDatabase(options.ConnectionString));

                services.AddWarpServer<FaultContext>(config =>
                {
                    config.UseSuiteProvider(options.ConnectionString);
                    config.ServerName = options.Name;
                    config.WorkerCount = options.Workers;
                    config.UseDispatcher = options.Dispatcher;

                    // Zero keeps the shipped default (no prefetch) rather than setting it.
                    if (options.Prefetch > 0)
                    {
                        config.PrefetchCount = options.Prefetch;
                    }

                    SuiteTimings.Apply(config);
                    options.Extras?.Apply(config);
                });
            })
            .Build();

        await host.RunAsync();
    }
}
