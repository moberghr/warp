using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using Microsoft.EntityFrameworkCore;
using Warp.Core;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Dashboard;
using Warp.MemoryFootprint;
using Warp.Provider.PostgreSql;
using Warp.Worker;

// Variants (MF_VARIANT):
//   A  empty minimal API, one GET endpoint
//   B  A + EF Core DbContext on PostgreSQL (Npgsql), opened once at startup
//   C  B + AddWarp (publish only, no server)
//   D  B + AddWarpServer, worker enabled, defaults
//   E  D + AddWarpDashboard / MapWarpDashboard
//   H  B + Hangfire server in the process (AddHangfire + AddHangfireServer, PostgreSQL storage, defaults)
//   HD H + the Hangfire dashboard (MapHangfireDashboard)
// `--migrate` recreates the database for the variant's model (run as its own process, before measuring).
// Optional knobs for D/E only (unset = Warp's defaults): MF_WORKERS, MF_PREFETCH, MF_DISPATCHER=0.
if (Environment.GetEnvironmentVariable("MF_EVENTS") is "1" or "gc")
{
    // JIT method loads and GC allocation ticks, aggregated in process (GET /__events); "gc": GC history only.
    RuntimeEvents.Start(Environment.GetEnvironmentVariable("MF_EVENTS")!);
}

var variant = (Environment.GetEnvironmentVariable("MF_VARIANT") ?? "A").ToUpperInvariant();
var connectionString = Environment.GetEnvironmentVariable("MF_CS")
    ?? "Host=localhost;Port=55432;Username=postgres;Password=postgres;Database=memfoot";
if (Environment.GetEnvironmentVariable("MF_MAXPOOL") is { Length: > 0 } maxPool)
{
    connectionString += ";Maximum Pool Size=" + maxPool;
}

// `--staged`: memory cost of jobs staged through IPublisher before and during the save (StagedJobs.cs), not a variant.
if (args.Contains("--staged"))
{
    await StagedJobs.RunAsync(connectionString);

    return;
}

var migrate = args.Contains("--migrate");

var hasDb = variant is not "A";
var hasWarp = variant is "C" or "D" or "E";
var hasServer = variant is "D" or "E";
var hasDashboard = variant is "E";
var hasHangfire = variant is "H" or "HD";

// The default template's builder (not the slim one): what an "empty ASP.NET app" is in practice.
var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

if (hasDb)
{
    builder.Services.AddDbContext<AppDbContext>(x => x.UseNpgsql(connectionString));
}

if (hasWarp && !hasServer)
{
    builder.Services.AddWarp<AppDbContext>(x => x.UsePostgreSql());
}

if (hasServer)
{
    builder.Services.AddWarpServer<AppDbContext>(x =>
    {
        x.UsePostgreSql();
        if (int.TryParse(Environment.GetEnvironmentVariable("MF_WORKERS"), CultureInfo.InvariantCulture, out var workers))
        {
            x.WorkerCount = workers;
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("MF_PREFETCH"), CultureInfo.InvariantCulture, out var prefetch))
        {
            x.PrefetchCount = prefetch;
        }

        if (string.Equals(Environment.GetEnvironmentVariable("MF_DISPATCHER"), "0", StringComparison.Ordinal))
        {
            x.UseDispatcher = false;
        }

        MemorySnapshot.WorkerCount = x.WorkerCount;

        if (string.Equals(Environment.GetEnvironmentVariable("MF_NOWORKER"), "1", StringComparison.Ordinal))
        {
            x.DisableWorker();
        }

        // Knock-out runs: a null interval keeps a server task registered but never runs it. "all" or a list of
        // interval property names (HealthCheckInterval,OrchestrationInterval,...).
        // Tick-rate experiments: MF_SCALE multiplies every idle cadence (or only MF_SCALE_PROPS) by that factor.
        if (double.TryParse(Environment.GetEnvironmentVariable("MF_SCALE"), CultureInfo.InvariantCulture, out var scale) && scale > 0)
        {
            KnockOut.Scale(x, scale, Environment.GetEnvironmentVariable("MF_SCALE_PROPS"));
        }

        if (Environment.GetEnvironmentVariable("MF_TASKS_OFF") is { Length: > 0 } tasksOff)
        {
            KnockOut.Apply(x, tasksOff);
        }
    });
}

if (hasDashboard)
{
    builder.Services.AddWarpDashboard();
}

if (hasHangfire)
{
    HangfireVariant.Register(builder.Services, connectionString);
}

var app = builder.Build();

if (migrate)
{
    if (hasDb)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureDeletedAsync();
        await db.Database.EnsureCreatedAsync();
        db.Items.Add(new Item { Name = "one" });
        await db.SaveChangesAsync();
    }

    if (hasHangfire)
    {
        HangfireVariant.Migrate(app.Services);
    }

    Console.WriteLine($"migrated variant {variant}");

    return;
}

if (hasDb)
{
    // "Opened once at startup": the cost a real app already pays for EF + Npgsql (model built, pool warm).
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Items.AsNoTracking().CountAsync();
}

// MF_STARTALLOC=<MB>: a burst of short-lived garbage at startup (a stand-in for a server's startup allocation),
// to see whether the burst changes how the GC sizes itself for the rest of the process's life.
if (int.TryParse(Environment.GetEnvironmentVariable("MF_STARTALLOC"), CultureInfo.InvariantCulture, out var startAllocMb) && startAllocMb > 0)
{
    IdleAllocator.Burst(startAllocMb);
}

// MF_RETAIN=<MB>: that much live heap in small long-lived objects (a stand-in for a server's live metadata), to
// see whether the live heap's size changes how much the GC keeps committed between collections.
if (int.TryParse(Environment.GetEnvironmentVariable("MF_RETAIN"), CultureInfo.InvariantCulture, out var retainMb) && retainMb > 0)
{
    IdleAllocator.Retain(retainMb);
}

// MF_IDLEALLOC=<KB per second>: allocates short-lived garbage at that rate (a stand-in for a server's idle
// allocation), to see whether the rate or the GC's budget decides the idle footprint.
if (int.TryParse(Environment.GetEnvironmentVariable("MF_IDLEALLOC"), CultureInfo.InvariantCulture, out var idleAllocKb) && idleAllocKb > 0)
{
    // MF_IDLEALLOC_THREADS: spread the same rate over that many concurrent allocators (thread pool), as a server's
    // tasks and workers allocate from many threads.
    var allocThreads = int.TryParse(Environment.GetEnvironmentVariable("MF_IDLEALLOC_THREADS"), CultureInfo.InvariantCulture, out var n) && n > 1 ? n : 1;
    for (var i = 0; i < allocThreads; i++)
    {
        _ = Task.Run(() => IdleAllocator.RunAsync(Math.Max(10, idleAllocKb / allocThreads), app.Lifetime.ApplicationStopping));
    }
}

// Startup timing (ms since the OS started the process): first request served, first job completed.
app.Lifetime.ApplicationStarted.Register(() => StartupTiming.Mark(ref StartupTiming.ReadyMs));
app.Use(async (http, next) =>
{
    await next(http);
    StartupTiming.Mark(ref StartupTiming.FirstRequestMs);
});

app.MapGet("/", () => "ok");

// The load endpoint. A returns text; B runs one small EF query; C..E run the same query and publish one
// job through the outbox (the worker in D/E then runs it).
app.MapGet("/work", async (HttpContext http) =>
{
    if (!hasDb)
    {
        return Results.Text("ok");
    }

    var db = http.RequestServices.GetRequiredService<AppDbContext>();
    var count = await db.Items.AsNoTracking().CountAsync();
    if (hasHangfire)
    {
        HangfireVariant.Enqueue(http.RequestServices);
    }

    if (hasWarp)
    {
        var publisher = http.RequestServices.GetRequiredService<IPublisher>();
        await publisher.Enqueue(new NoopJob());
        await publisher.SaveChangesAsync();
    }

    return Results.Text(count.ToString(CultureInfo.InvariantCulture));
});

// Jobs not yet finished (D/E: the driver waits for 0 after the load).
app.MapGet("/__pending", async (HttpContext http) =>
{
    if (hasHangfire)
    {
        return Results.Text(HangfireVariant.Pending(http.RequestServices).ToString(CultureInfo.InvariantCulture));
    }

    if (!hasWarp)
    {
        return Results.Text("0");
    }

    var db = http.RequestServices.GetRequiredService<AppDbContext>();
    var pending = await db.Set<Job>()
        .Where(x => x.CurrentState != State.Completed)
        .CountAsync();

    return Results.Text(pending.ToString(CultureInfo.InvariantCulture));
});

app.MapGet("/__mem", () => Results.Json(MemorySnapshot.Take(variant)));
app.MapGet("/__events", (bool? reset, int? top) => Results.Json(RuntimeEvents.Snapshot(reset ?? false, top ?? 60)));
app.MapGet("/__threads", () => Results.Json(MemorySnapshot.ThreadNames()));

// glibc malloc_trim(0): returns free allocator memory to the OS. The RSS drop it causes is memory malloc held
// free (fragmentation / arena retention), measured rather than inferred.
app.MapPost("/__trim", () =>
{
    Breakdown.Trim();

    return Results.Json(MemorySnapshot.Take(variant));
});
app.MapPost("/__gc", () =>
{
    // Separates "garbage not yet collected" from "memory held": full blocking compacting collection,
    // LOH included, finalizers run, then again for what the finalizers freed.
    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

    return Results.Json(MemorySnapshot.Take(variant));
});

if (hasDashboard)
{
    app.MapWarpDashboard();
}

if (variant is "HD")
{
    HangfireVariant.MapDashboard(app);
}

await app.RunAsync();

namespace Warp.MemoryFootprint
{
    public sealed class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options)
            : base(options)
        {
        }

        public DbSet<Item> Items => Set<Item>();
    }

    public sealed class Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    public sealed class NoopJob : Warp.Core.Handlers.IJob;

    public sealed class NoopJobHandler : Warp.Core.Handlers.IJobHandler<NoopJob>
    {
        public Task HandleAsync(NoopJob message, CancellationToken cancellationToken)
        {
            StartupTiming.Mark(ref StartupTiming.FirstJobMs);

            return Task.CompletedTask;
        }
    }

    public static class StartupTiming
    {
        private static readonly DateTime ProcessStart = Process.GetCurrentProcess().StartTime.ToUniversalTime();

        public static long ReadyMs = -1;

        public static long FirstRequestMs = -1;

        public static long FirstJobMs = -1;

        public static void Mark(ref long slot)
        {
            if (Interlocked.Read(ref slot) >= 0)
            {
                return;
            }

            var ms = (long)(DateTime.UtcNow - ProcessStart).TotalMilliseconds;
            Interlocked.CompareExchange(ref slot, ms, -1);
        }
    }

    public static class MemorySnapshot
    {
        // The worker count the job server ends up with (Warp's WorkerCount, Hangfire's BackgroundJobServerOptions).
        public static int WorkerCount { get; set; } = -1;

        public static Dictionary<string, object?> Take(string variant)
        {
            using var process = Process.GetCurrentProcess();
            var info = GC.GetGCMemoryInfo(GCKind.Any);
            var result = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["variant"] = variant,
                ["os"] = Environment.OSVersion.Platform.ToString(),
                ["processorCount"] = Environment.ProcessorCount,
                ["isServerGC"] = GCSettings.IsServerGC,
                ["latencyMode"] = GCSettings.LatencyMode.ToString(),
                ["workingSet"] = process.WorkingSet64,
                ["privateBytes"] = process.PrivateMemorySize64,
                ["gcHeapSize"] = info.HeapSizeBytes,
                ["gcCommitted"] = info.TotalCommittedBytes,
                ["gcFragmented"] = info.FragmentedBytes,
                ["gcIndex"] = info.Index,
                ["gcTotalMemory"] = GC.GetTotalMemory(false),
                ["gcTotalAvailable"] = info.TotalAvailableMemoryBytes,
                ["gcHighLoadThreshold"] = info.HighMemoryLoadThresholdBytes,
                ["gcPinned"] = info.PinnedObjectsCount,
                ["gcGen0Count"] = GC.CollectionCount(0),
                ["gcGen1Count"] = GC.CollectionCount(1),
                ["gcGen2Count"] = GC.CollectionCount(2),
                ["allocatedBytes"] = GC.GetTotalAllocatedBytes(),
                ["gcConfig"] = GC.GetConfigurationVariables().ToDictionary(x => x.Key, x => x.Value.ToString(), StringComparer.Ordinal),
                ["osThreads"] = process.Threads.Count,
                ["threadPoolThreads"] = ThreadPool.ThreadCount,
                ["assemblies"] = AppDomain.CurrentDomain.GetAssemblies().Length,
                ["readyMs"] = StartupTiming.ReadyMs,
                ["firstRequestMs"] = StartupTiming.FirstRequestMs,
                ["firstJobMs"] = StartupTiming.FirstJobMs,
                ["r2rBuild"] = Environment.GetEnvironmentVariable("MF_BUILD"),
                ["workerCount"] = WorkerCount,
            };

            if (OperatingSystem.IsLinux())
            {
                foreach (var line in File.ReadAllLines("/proc/self/status"))
                {
                    var parts = line.Split(':', 2);
                    if (parts.Length == 2 && parts[0] is "VmRSS" or "RssAnon" or "RssFile" or "RssShmem" or "VmHWM" or "Threads")
                    {
                        result["proc_" + parts[0]] = parts[1].Trim();
                    }
                }

                const string cgroupMemory = "/sys/fs/cgroup/memory.current";
                if (File.Exists(cgroupMemory))
                {
                    result["cgroupMemoryCurrent"] = File.ReadAllText(cgroupMemory).Trim();
                }

                result["smaps"] = Breakdown.Smaps();
                result["malloc"] = Breakdown.Malloc();
                result["cgroupStat"] = Breakdown.CgroupStat();
            }

            result["jitMethods"] = System.Runtime.JitInfo.GetCompiledMethodCount();
            result["jitILBytes"] = System.Runtime.JitInfo.GetCompiledILBytes();
            result["jitTimeMs"] = System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds;
            result["timers"] = Timer.ActiveCount;
            result["threadPoolPending"] = ThreadPool.PendingWorkItemCount;
            result["assemblyNames"] = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetName().Name).Order(StringComparer.Ordinal).ToArray();

            return result;
        }

        public static Dictionary<string, int> ThreadNames()
        {
            // Linux only: the kernel keeps each thread's (15-char) name; .NET sets it from Thread.Name.
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            if (!OperatingSystem.IsLinux())
            {
                return result;
            }

            foreach (var task in Directory.GetDirectories("/proc/self/task"))
            {
                var name = File.ReadAllText(Path.Combine(task, "comm")).Trim();
                result[name] = result.GetValueOrDefault(name) + 1;
            }

            return result;
        }
    }
}
