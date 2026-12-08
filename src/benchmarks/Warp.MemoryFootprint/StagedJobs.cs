using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Provider.PostgreSql;

namespace Warp.MemoryFootprint;

/// <summary>
/// <c>--staged</c>: what one staged job costs on the outbox path. Stages N jobs through <see cref="IPublisher"/> on
/// one context (no save), reports live heap per job after a full blocking GC, then saves and reports the live-heap
/// peak during <c>SaveChangesAsync</c> (a sampler thread forces a blocking GC every <c>MF_SAMPLE_MS</c>). The floor
/// runs the same steps with N rows of a two-column entity (<see cref="FloorRow"/>) on the same context.
/// <para>
/// Env: <c>MF_CS</c> (connection string; the database is recreated), <c>MF_N</c> (comma list, default 10000,50000),
/// <c>MF_MODES</c> (jobs,floor; see <see cref="RunOnceAsync"/>), <c>MF_SAMPLE_MS</c> (25), <c>MF_PAUSE_DIR</c>: when
/// set, the run stops at "staged" (before the save), "saving" (at the save's <c>MF_PAUSE_AT</c>-th database command,
/// default 1) and "after-scope" of the first N and waits for <c>&lt;dir&gt;/&lt;label&gt;.go</c>, so
/// <c>dotnet-gcdump collect -p &lt;pid&gt;</c> can take a type breakdown there (a gcdump of a heap this size is
/// sampled: use it for types and per-object sizes, the printed deltas for totals). <c>MF_NOWARP=1</c> (floor only,
/// no AddWarp), <c>MF_NOINTERCEPT=1</c>, <c>MF_CLEARPOOL=1</c>, <c>MF_PROBEQUERY=0</c>: the retention checks.
/// </para>
/// </summary>
public static class StagedJobs
{
    public static async Task RunAsync(string connectionString)
    {
        var sizes = (Environment.GetEnvironmentVariable("MF_N") ?? "10000,50000")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => int.Parse(x, CultureInfo.InvariantCulture))
            .ToArray();
        var modes = (Environment.GetEnvironmentVariable("MF_MODES") ?? "jobs,floor").Split(',', StringSplitOptions.RemoveEmptyEntries);
        var sampleMs = int.TryParse(Environment.GetEnvironmentVariable("MF_SAMPLE_MS"), CultureInfo.InvariantCulture, out var ms) ? ms : 25;
        var pauseDir = Environment.GetEnvironmentVariable("MF_PAUSE_DIR");

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var commands = new CommandCounter();
        builder.Services.AddDbContext<StagedDbContext>(x =>
        {
            x.UseNpgsql(connectionString);
            if (Environment.GetEnvironmentVariable("MF_NOINTERCEPT") != "1")
            {
                x.AddInterceptors(commands);
            }
        });

        if (Environment.GetEnvironmentVariable("MF_NOWARP") != "1")
        {
            builder.Services.AddWarp<StagedDbContext>(x => x.UsePostgreSql());
        }

        using var host = builder.Build();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StagedDbContext>();
            await db.Database.EnsureDeletedAsync();
            await db.Database.EnsureCreatedAsync();
        }

        Console.WriteLine($"pid={Environment.ProcessId} serverGC={GCSettings.IsServerGC} concurrent={GCSettings.LatencyMode}");

        // Warm-up: JIT, model, pools, the publish pipeline, both entity types.
        foreach (var mode in modes)
        {
            await RunOnceAsync(host.Services, mode, 200, sampleMs, commands, null, quiet: true);
        }

        var first = true;
        foreach (var n in sizes)
        {
            foreach (var mode in modes)
            {
                await RunOnceAsync(host.Services, mode, n, sampleMs, commands, first ? pauseDir : null, quiet: false);
            }

            first = false;
        }
    }

    // Modes:
    //   jobs        IPublisher.Enqueue, saved with IPublisher.SaveChangesAsync
    //   jobs-dbsave IPublisher.Enqueue, saved with the context's own SaveChangesAsync (the host's usual outbox shape)
    //   floor       FloorRow (Guid + string) added to the same context
    //   objects     the Job + JobLog objects Warp builds, held in a list, never tracked (Warp's own part, no EF)
    //   attach      the same objects built first, then added to the context (EF's part for Warp's rows)
    //   jobs-chunked(-clear) IPublisher.Enqueue, saved every MF_CHUNK jobs (5000) inside one explicit transaction,
    //               committed once; -clear also calls ChangeTracker.Clear() after each chunk's save. Peak covers the
    //               whole loop; afterSave is after the last save, before the commit.
    private static async Task RunOnceAsync(IServiceProvider services, string mode, int n, int sampleMs, CommandCounter commands, string? pauseDir, bool quiet)
    {
        var m = await MeasureScopeAsync(services, mode, n, sampleMs, commands, pauseDir);
        var afterReturn = LiveBytes();
        var aliveAfterScope = m.Probe?.IsAlive ?? false;
        if (Environment.GetEnvironmentVariable("MF_CLEARPOOL") == "1")
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
        }

        // One small query on a new scope: the last save's whole graph (context, entries, last batch) stays reachable
        // after its scope ends until the next database command, without Warp too (EF Core + Npgsql); without this
        // the next run's baseline carries the previous save. MF_PROBEQUERY=0 shows it.
        if (Environment.GetEnvironmentVariable("MF_PROBEQUERY") != "0")
        {
            await using var probeScope = services.CreateAsyncScope();
            await probeScope.ServiceProvider.GetRequiredService<StagedDbContext>().FloorRows.AsNoTracking().CountAsync();
        }

        var afterClear = LiveBytes();
        var alive = m.Probe?.IsAlive ?? false;
        Pause(pauseDir, $"after-scope-{mode}-{n}");

        if (quiet)
        {
            return;
        }

        static string PerJob(long bytes, int n) => (bytes / (double)n).ToString("N0", CultureInfo.InvariantCulture);
        Console.WriteLine(
            $"mode={mode} n={n} base={m.Before / 1024 / 1024}MB "
            + $"built/job={PerJob(m.Built - m.Before, n)}B staged/job={PerJob(m.Staged - m.Before, n)}B peakDuringSave/job={PerJob(m.Peak - m.Before, n)}B "
            + $"afterSave(tracked Unchanged)/job={PerJob(m.AfterSave - m.Before, n)}B afterScope/job={PerJob(afterReturn - m.Before, n)}B contextAlive={aliveAfterScope} afterPoolClearOrProbe: contextAlive={alive} /job={PerJob(afterClear - m.Before, n)}B "
            + $"allocStage/job={PerJob(m.AllocStage, n)}B allocSave/job={PerJob(m.AllocSave, n)}B "
            + $"stage={m.StageTime.TotalMilliseconds:F0}ms save={m.SaveTime.TotalMilliseconds:F0}ms "
            + $"dbCommands={commands.Commands} dbParams={commands.Parameters} sqlChars={commands.SqlChars} {m.Shared}");
    }

    private static async Task<Measurement> MeasureScopeAsync(IServiceProvider services, string mode, int n, int sampleMs, CommandCounter commands, string? pauseDir)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StagedDbContext>();
        var publisher = scope.ServiceProvider.GetService<IPublisher>()!;
        var m = new Measurement { Before = LiveBytes(), Probe = new WeakReference(db) };
        if (mode.StartsWith("jobs-chunked", StringComparison.Ordinal))
        {
            await StageInChunksAsync(db, publisher, n, sampleMs, clear: mode.EndsWith("-clear", StringComparison.Ordinal), m);

            return m;
        }

        var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        var built = mode is "objects" or "attach" ? BuildLikePublisher(n) : null;
        m.Built = LiveBytes();
        for (var i = 0; i < n; i++)
        {
            switch (mode)
            {
                case "jobs" or "jobs-dbsave":
                    await publisher.Enqueue(new StagedJob(i, "note-" + i.ToString(CultureInfo.InvariantCulture)));
                    break;
                case "floor":
                    db.FloorRows.Add(new FloorRow { Id = Guid.CreateVersion7(), Name = "note-" + i.ToString(CultureInfo.InvariantCulture) });
                    break;
                case "attach":
                    db.Add(built![i].Job);
                    db.Add(built[i].Log);
                    break;
            }
        }

        m.StageTime = sw.Elapsed;
        m.AllocStage = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
        m.Staged = LiveBytes();
        m.Shared = mode == "jobs" ? Sharing(db) : string.Empty;
        Pause(pauseDir, $"staged-{mode}-{n}");

        commands.Reset(pauseDir == null ? null : () => Pause(pauseDir, $"saving-{mode}-{n}"));
        var sampler = new PeakSampler(sampleMs);
        alloc0 = GC.GetTotalAllocatedBytes(precise: true);
        sw.Restart();
        if (string.Equals(mode, "jobs", StringComparison.Ordinal))
        {
            await publisher.SaveChangesAsync();
        }
        else if (mode != "objects")
        {
            await db.SaveChangesAsync();
        }

        m.SaveTime = sw.Elapsed;
        m.AllocSave = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
        m.Peak = sampler.Stop();
        m.AfterSave = LiveBytes();
        GC.KeepAlive(built);

        return m;
    }

    private static async Task StageInChunksAsync(StagedDbContext db, IPublisher publisher, int n, int sampleMs, bool clear, Measurement m)
    {
        var chunk = int.TryParse(Environment.GetEnvironmentVariable("MF_CHUNK"), CultureInfo.InvariantCulture, out var c) ? c : 5000;
        var sampler = new PeakSampler(sampleMs);
        var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        await using var transaction = await db.Database.BeginTransactionAsync();
        for (var i = 0; i < n; i++)
        {
            await publisher.Enqueue(new StagedJob(i, "note-" + i.ToString(CultureInfo.InvariantCulture)));
            if ((i + 1) % chunk != 0 && i != n - 1)
            {
                continue;
            }

            await publisher.SaveChangesAsync();
            if (clear)
            {
                db.ChangeTracker.Clear();
            }
        }

        m.SaveTime = sw.Elapsed;
        m.AllocSave = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
        m.Peak = sampler.Stop();
        m.AfterSave = LiveBytes();
        await transaction.CommitAsync();
    }

    // The objects JobStaging.CreateJob builds for one Enqueue with no publish behaviors, no Activity and no parent.
    private static (Job Job, JobLog Log)[] BuildLikePublisher(int n)
    {
        var result = new (Job, JobLog)[n];
        for (var i = 0; i < n; i++)
        {
            var now = DateTime.UtcNow;
            var message = new StagedJob(i, "note-" + i.ToString(CultureInfo.InvariantCulture));
            var job = new Job
            {
                CreateTime = now,
                Message = System.Text.Json.JsonSerializer.Serialize(message),
                Type = message.GetType().AssemblyQualifiedName,
                ScheduleTime = now,
                CurrentState = Warp.Core.Enums.State.Enqueued,
                Queue = "default",
            };
            job.TraceId = job.Id;
            var log = new JobLog
            {
                JobId = job.Id,
                EventType = "Created",
                Level = "Information",
                Timestamp = now,
                Message = $"Job created in queue \"{job.Queue}\"",
            };
            result[i] = (job, log);
        }

        return result;
    }

    // Whether the strings Warp puts on every staged row are one instance or one per row.
    private static string Sharing(StagedDbContext db)
    {
        var jobs = db.ChangeTracker.Entries<Job>().Take(2).Select(x => x.Entity).ToArray();
        var logs = db.ChangeTracker.Entries<JobLog>().Take(2).Select(x => x.Entity).ToArray();
        if (jobs.Length < 2 || logs.Length < 2)
        {
            return string.Empty;
        }

        return $"sharedType={ReferenceEquals(jobs[0].Type, jobs[1].Type)}({jobs[0].Type!.Length}ch) "
            + $"sharedQueue={ReferenceEquals(jobs[0].Queue, jobs[1].Queue)} "
            + $"sharedLogMessage={ReferenceEquals(logs[0].Message, logs[1].Message)}({logs[0].Message.Length}ch) "
            + $"payload={jobs[0].Message!.Length}ch metadataNull={jobs[0].Metadata is null}";
    }

    private static long LiveBytes()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        return HeapAfterFullGc();
    }

    // Not GC.GetTotalMemory: right after a large allocation burst it read 176 MB where the heap after the compacting
    // collection was 93 MB. The last full blocking GC's heap size, less its fragmentation, is what survived it.
    private static long HeapAfterFullGc()
    {
        var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);

        return info.HeapSizeBytes - info.FragmentedBytes;
    }

    private static void Pause(string? pauseDir, string label)
    {
        if (pauseDir == null)
        {
            return;
        }

        LiveBytes();
        var go = Path.Combine(pauseDir, label + ".go");
        Console.WriteLine($"PAUSE {label} pid={Environment.ProcessId} (touch {go})");
        while (!File.Exists(go))
        {
            Thread.Sleep(200);
        }
    }

    private sealed class Measurement
    {
        public long Before { get; set; }

        public long Built { get; set; }

        public long Staged { get; set; }

        public long Peak { get; set; }

        public long AfterSave { get; set; }

        public long AllocStage { get; set; }

        public long AllocSave { get; set; }

        public TimeSpan StageTime { get; set; }

        public TimeSpan SaveTime { get; set; }

        public string Shared { get; set; } = string.Empty;

        public WeakReference? Probe { get; set; }
    }

    // Live heap peak: a thread that forces a full blocking GC every interval and keeps the largest heap after it.
    private sealed class PeakSampler
    {
        private readonly Thread _thread;
        private readonly int _intervalMs;
        private volatile bool _stop;
        private long _peak;

        public PeakSampler(int intervalMs)
        {
            _intervalMs = intervalMs;
            _thread = new Thread(Loop) { IsBackground = true, Name = "peak-sampler" };
            _thread.Start();
        }

        public long Stop()
        {
            _stop = true;
            _thread.Join();

            return _peak;
        }

        private void Loop()
        {
            while (!_stop)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
                _peak = Math.Max(_peak, HeapAfterFullGc());
                Thread.Sleep(_intervalMs);
            }
        }
    }

    // Counts what EF sends for a save (batches = commands) and runs a hook at command MF_PAUSE_AT (default 1; the pause
    // for a dump).
    private sealed class CommandCounter : DbCommandInterceptor
    {
        private static readonly int PauseAt = int.TryParse(Environment.GetEnvironmentVariable("MF_PAUSE_AT"), CultureInfo.InvariantCulture, out var at) ? at : 1;
        private Action? _onFirst;

        public int Commands { get; private set; }

        public long Parameters { get; private set; }

        public long SqlChars { get; private set; }

        public void Reset(Action? onFirst)
        {
            Commands = 0;
            Parameters = 0;
            SqlChars = 0;
            _onFirst = onFirst;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count(command);

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count(command);

            return ValueTask.FromResult(result);
        }

        private void Count(DbCommand command)
        {
            Commands++;
            Parameters += command.Parameters.Count;
            SqlChars += command.CommandText.Length;
            if (Commands < PauseAt)
            {
                return;
            }

            var hook = _onFirst;
            _onFirst = null;
            hook?.Invoke();
        }
    }
}

public sealed class StagedDbContext : DbContext
{
    public StagedDbContext(DbContextOptions<StagedDbContext> options)
        : base(options)
    {
    }

    public DbSet<FloorRow> FloorRows => Set<FloorRow>();
}

// The floor: two columns, client-generated key (as Job's), no navigations.
public sealed class FloorRow
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

public sealed record StagedJob(int OrderId, string Note) : Warp.Core.Handlers.IJob;

public sealed class StagedJobHandler : Warp.Core.Handlers.IJobHandler<StagedJob>
{
    public Task HandleAsync(StagedJob message, CancellationToken cancellationToken) => Task.CompletedTask;
}
