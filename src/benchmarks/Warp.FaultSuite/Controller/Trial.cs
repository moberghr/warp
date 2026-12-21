using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Effects;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;
using Warp.Provider.PostgreSql;

namespace Warp.FaultSuite.Controller;

/// <summary>
/// One trial: its database, its folder (logs, effect store, gate), the controller's own Warp host (a publisher
/// and an observer, never a server, so it claims nothing), the worker processes it started, and what it
/// accepted. Every wait here is on a condition read from the database or the effect store, with a deadline;
/// nothing waits a fixed time.
/// </summary>
public sealed class Trial : IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan StartDeadline = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StopDeadline = TimeSpan.FromSeconds(30);

    private readonly IHost _host;
    private readonly List<WorkerProcess> _workers = [];
    private readonly List<ProcessDeath> _deaths = [];
    private readonly List<(Guid Id, string Kind)> _accepted = [];
    private readonly List<string> _journal = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    internal Trial(string folder, string connectionString, IHost host)
    {
        Folder = folder;
        ConnectionString = connectionString;
        _host = host;
        Effects = new EffectStore(Path.Combine(folder, "effects.db"));
        Gate = new Gate(Path.Combine(folder, "gate-open"));
    }

    public string Folder { get; }

    public string ConnectionString { get; }

    public EffectStore Effects { get; }

    public Gate Gate { get; }

    public IReadOnlyList<ProcessDeath> Deaths => _deaths;

    public IReadOnlyList<string> Journal => _journal;

    public IReadOnlyList<(Guid Id, string Kind)> Accepted => _accepted;

    public static async Task<Trial> CreateAsync(string folder, string connectionString)
    {
        Directory.CreateDirectory(folder);
        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddDbContext<FaultContext>(db => db
                    .UseNpgsql(connectionString)
                    .UseSnakeCaseNamingConvention());
                services.AddWarp<FaultContext>(config => config.UsePostgreSql());
            })
            .Build();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<FaultContext>().Database.EnsureCreatedAsync();
        }

        await host.StartAsync();
        var trial = new Trial(folder, connectionString, host);
        trial.Effects.Initialize();

        return trial;
    }

    public void Note(string line) => _journal.Add($"{_clock.Elapsed.TotalSeconds,7:F2}s  {line}");

    /// <summary>Starts a worker process and returns once its server row has beaten since the launch.</summary>
    public async Task<WorkerProcess> StartWorkerAsync(string name, int workers)
    {
        var launchedAt = await DatabaseNowAsync();
        var options = new WorkerOptions(name, ConnectionString, workers, Path.Combine(Folder, "effects.db"), Path.Combine(Folder, "gate-open"));
        var worker = WorkerProcess.Start(options, Path.Combine(Folder, $"{name}.log"));
        _workers.Add(worker);

        await WaitUntilAsync(
            $"worker {name} registered",
            StartDeadline,
            async () =>
            {
                if (worker.HasExited)
                {
                    throw new InvalidOperationException($"Worker {name} (pid {worker.Pid}) exited during startup; see {name}.log.");
                }

                return await QueryAsync(context => context.Set<Server>()
                    .Where(x => x.ServerName == name)
                    .Where(x => x.LastHeartbeatTime >= launchedAt)
                    .AnyAsync());
            });
        Note($"started {name} (pid {worker.Pid}, {workers} workers)");

        return worker;
    }

    /// <summary>Enqueues jobs in one committed save; only then are their ids accepted.</summary>
    public async Task<IReadOnlyList<Guid>> PublishAsync<T>(int count, string kind)
        where T : class, Warp.Core.Handlers.IJob, new()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
        var ids = new List<Guid>(count);
        for (var i = 0; i < count; i++)
        {
            ids.Add(await publisher.Enqueue(new T()));
        }

        await publisher.SaveChangesAsync();
        _accepted.AddRange(ids.Select(x => (x, kind)));
        Note($"published {count} {kind} jobs");

        return ids;
    }

    public async Task KillAsync(WorkerProcess worker)
    {
        var diedAt = await worker.KillAsync();
        _deaths.Add(new ProcessDeath(worker.Pid, diedAt));
        Note($"SIGKILL {worker.Options.Name} (pid {worker.Pid})");
    }

    /// <summary>The database's own clock, the one Warp stamps job logs with.</summary>
    public Task<DateTime> DatabaseNowAsync() =>
        QueryAsync(context => context.Database
            .SqlQueryRaw<DateTime>("SELECT now() AS \"Value\"")
            .SingleAsync());

    public Task<int> CountAsync(IReadOnlyCollection<Guid> ids, State state) =>
        QueryAsync(context => context.Set<Job>()
            .Where(x => ids.Contains(x.Id))
            .Where(x => x.CurrentState == state)
            .CountAsync());

    /// <summary>The latest terminal log time among the given jobs, on the database clock.</summary>
    public Task<DateTime?> LastTerminalAsync(IReadOnlyCollection<Guid> ids) =>
        QueryAsync(context => context.Set<JobLog>()
            .Where(x => ids.Contains(x.JobId))
            .Where(x => x.EventType == LedgerEventTypes.Completed
                || x.EventType == LedgerEventTypes.Failed
                || x.EventType == LedgerEventTypes.Deleted)
            .MaxAsync(x => (DateTime?)x.Timestamp));

    public async Task<T> QueryAsync<T>(Func<FaultContext, Task<T>> query)
    {
        await using var scope = _host.Services.CreateAsyncScope();

        return await query(scope.ServiceProvider.GetRequiredService<FaultContext>());
    }

    public async Task WaitUntilAsync(string what, TimeSpan deadline, Func<Task<bool>> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed > deadline)
            {
                throw new TimeoutException($"Timed out after {deadline.TotalSeconds:F0}s waiting for: {what}");
            }

            await Task.Delay(PollInterval);
        }

        Note($"reached: {what} ({watch.Elapsed.TotalSeconds:F1}s)");
    }

    /// <summary>
    /// Waits until no accepted job is still active. Returns the ids still active at the deadline (empty when the
    /// trial quiesced), which are liveness failures.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> QuiesceAsync(TimeSpan deadline)
    {
        var ids = _accepted.ConvertAll(x => x.Id);
        try
        {
            await WaitUntilAsync("every accepted job terminal", deadline, async () => (await ActiveAsync(ids)).Count == 0);

            return [];
        }
        catch (TimeoutException)
        {
            return await ActiveAsync(ids);
        }
    }

    /// <summary>Stops every live worker with SIGTERM, so counter buffers flush and late writes finish.</summary>
    public async Task StopAllAsync()
    {
        foreach (var worker in _workers.Where(x => !x.HasExited))
        {
            var clean = await worker.StopAsync(StopDeadline);
            Note(clean ? $"stopped {worker.Options.Name}" : $"{worker.Options.Name} did not stop within {StopDeadline.TotalSeconds:F0}s and was killed");
        }
    }

    public async Task<(LedgerSnapshot Snapshot, LedgerResult Result)> CheckAsync(IReadOnlyList<ExpectedJob> jobs, TrialRules rules)
    {
        var snapshot = await QueryAsync(context => LedgerReader.ReadAsync(context));
        var attempts = await Effects.ReadAttemptsAsync();

        return (snapshot, LedgerCheck.Evaluate(snapshot, new LedgerInput(jobs, attempts, _deaths, rules)));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers)
        {
            worker.Dispose();
        }

        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<List<Guid>> ActiveAsync(List<Guid> ids) =>
        QueryAsync(context => context.Set<Job>()
            .Where(x => ids.Contains(x.Id))
            .Where(x => x.CurrentState == State.Enqueued
                || x.CurrentState == State.Processing
                || x.CurrentState == State.Scheduled
                || x.CurrentState == State.Awaiting)
            .Select(x => x.Id)
            .ToListAsync());
}
