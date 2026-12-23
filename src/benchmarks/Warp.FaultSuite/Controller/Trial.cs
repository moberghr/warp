using System.Data;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.NoRestart;
using Warp.FaultSuite.Effects;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Controller;

/// <summary>
/// One trial: its database, its folder (logs, effect store, gate), the controller's own Warp host (a publisher
/// and an observer, never a server, so it claims nothing), the worker processes it started, and what it
/// accepted. Every wait here is on a condition read from the database or the effect store, with a deadline;
/// nothing waits a fixed time.
/// </summary>
public sealed partial class Trial : IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan StartDeadline = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StopDeadline = TimeSpan.FromSeconds(30);

    private readonly IHost _host;
    private readonly List<WorkerProcess> _workers = [];
    private readonly List<ProcessDeath> _deaths = [];
    private readonly List<(Guid Id, string Kind)> _accepted = [];
    private readonly Lock _acceptedLock = new();
    private readonly List<string> _journal = [];
    private readonly List<(string Name, string Value)> _measurements = [];
    private readonly Dictionary<WorkerProcess, Relay> _relays = [];
    private readonly HashSet<int> _stopped = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    internal Trial(string folder, string connectionString, IHost host, CancellationToken stopping)
    {
        Folder = folder;
        Stopping = stopping;
        ConnectionString = connectionString;
        _host = host;
        Effects = new EffectStore(Path.Combine(folder, "effects.db"));
        Gate = new Gate(Path.Combine(folder, "gate-open"));
    }

    public string Folder { get; }

    public string ConnectionString { get; }

    /// <summary>Cancelled when the run is stopped (Ctrl+C, SIGTERM): every wait ends, and the trial unwinds through its disposal.</summary>
    public CancellationToken Stopping { get; }

    public EffectStore Effects { get; }

    public Gate Gate { get; }

    public IReadOnlyList<ProcessDeath> Deaths => _deaths;

    public IReadOnlyList<string> Journal => _journal;

    public IReadOnlyList<(Guid Id, string Kind)> Accepted => _accepted;

    public IReadOnlyList<(string Name, string Value)> Measurements => _measurements;

    public static async Task<Trial> CreateAsync(string folder, string connectionString, CancellationToken stopping)
    {
        Directory.CreateDirectory(folder);
        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddDbContext<FaultContext>(db => db.UseSuiteDatabase(connectionString));
                // [NoRestart] is stamped on the job at publish, so the controller's publisher carries the addon.
                services.AddWarp<FaultContext>(config => config.UseSuiteProvider(connectionString).AddNoRestart());
            })
            .Build();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<FaultContext>().Database.EnsureCreatedAsync();
        }

        await host.StartAsync();
        var trial = new Trial(folder, connectionString, host, stopping);
        trial.Effects.Initialize();

        return trial;
    }

    public void Note(string line) => _journal.Add($"{_clock.Elapsed.TotalSeconds,7:F2}s  {line}");

    /// <summary>A number the report shows for this trial; never decides it.</summary>
    public void Measure(string name, TimeSpan? value) =>
        _measurements.Add((name, value is { } time ? $"{time.TotalSeconds:F1} s" : "-"));

    public void Measure(string name, string value) => _measurements.Add((name, value));

    public void Measure(string name, long value) => _measurements.Add((name, value.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>
    /// Starts a worker process and returns once its server row has beaten since the launch. A relayed worker
    /// reaches the database only through its own <see cref="Relay"/>, which the trial can then cut.
    /// </summary>
    public async Task<WorkerProcess> StartWorkerAsync(string name, int workers, bool dispatcher = true, bool relayed = false, int prefetch = 0, Func<WorkerOptions, WorkerOptions>? configure = null)
    {
        var launchedAt = await DatabaseNowAsync();
        Relay? relay = null;
        var connectionString = ConnectionString;
        if (relayed)
        {
            var (host, port) = SuiteProvider.Target(ConnectionString);
            relay = new Relay(host, port);
            connectionString = SuiteProvider.ThroughRelay(ConnectionString, relay.Port);
        }

        var options = new WorkerOptions(name, connectionString, workers, Path.Combine(Folder, "effects.db"), Path.Combine(Folder, "gate-open"), dispatcher, prefetch);
        options = configure?.Invoke(options) ?? options;
        var worker = WorkerProcess.Start(options, Path.Combine(Folder, $"{name}.log"));
        _workers.Add(worker);
        if (relay is not null)
        {
            _relays[worker] = relay;
        }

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
        Note($"started {name} (pid {worker.Pid}, {workers} workers, {(dispatcher ? "dispatcher" : "single-worker")} mode{(prefetch > 0 ? $", prefetch {prefetch}" : string.Empty)}{(relayed ? ", through a relay" : string.Empty)})");

        return worker;
    }

    /// <summary>Enqueues jobs in one committed save; only then are their ids accepted.</summary>
    public async Task<IReadOnlyList<Guid>> PublishAsync<T>(int count, string kind, bool note = true)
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
        lock (_acceptedLock)
        {
            _accepted.AddRange(ids.Select(x => (x, kind)));
        }

        if (note)
        {
            Note($"published {count} {kind} jobs");
        }

        return ids;
    }

    /// <summary>
    /// Who holds the stale-job recovery task's lease now, and which server ran it last, by server name, read from
    /// its <see cref="ClusterTask"/> row on the database clock.
    /// </summary>
    public async Task<string> RecoveryLeaseAsync()
    {
        var now = await DatabaseNowAsync();
        var lease = await QueryAsync(context => context.Set<ClusterTask>()
            .Where(x => x.Name == "StaleJobRecovery")
            .Select(x => new { x.ClaimedBy, x.LeaseUntil, x.LastServerId })
            .SingleOrDefaultAsync());
        if (lease is null)
        {
            return "no lease row";
        }

        var servers = await QueryAsync(context => context.Set<Server>()
            .Select(x => new { x.Id, x.ServerName })
            .ToDictionaryAsync(x => x.Id, x => x.ServerName));
        string NameOf(Guid? id) => id is { } value ? servers.GetValueOrDefault(value, value.ToString()[..8]) : "-";
        var held = lease.LeaseUntil is { } until && until > now
            ? $"{NameOf(lease.ClaimedBy)} for {(until - now).TotalSeconds:F1} s more"
            : "nobody";

        return $"held by {held}, last run by {NameOf(lease.LastServerId)}";
    }

    public Relay RelayOf(WorkerProcess worker) => _relays[worker];

    public void SetRelay(WorkerProcess worker, RelayMode mode)
    {
        _relays[worker].Set(mode);
        Note($"relay of {worker.Options.Name}: {mode}");
    }

    /// <summary>
    /// From now on the database's answers are discarded on each of the worker's connections that sends a statement
    /// containing <paramref name="marker"/> (after <paramref name="passTdsReplies"/> SQL Server replies, or from its
    /// next send containing <paramref name="dropFrom"/>); its other connections pass.
    /// </summary>
    public void DropRepliesAfter(WorkerProcess worker, string marker, int passTdsReplies = 0, string? dropFrom = null)
    {
        _relays[worker].SetMarker(marker, passTdsReplies, dropFrom);
        _relays[worker].Set(RelayMode.DropRepliesAfterMarker);
        Note($"relay of {worker.Options.Name}: answers dropped on a connection once it sends the marked statement");
    }

    /// <summary>The worker's connections that sent the marked statement (<see cref="DropRepliesAfter"/>).</summary>
    public long MarkedConnections(WorkerProcess worker) => _relays[worker].MarkedConnections;

    public void ResetRelay(WorkerProcess worker)
    {
        _relays[worker].ResetAll();
        Note($"relay of {worker.Options.Name}: every connection reset");
    }

    public async Task PauseAsync(WorkerProcess worker)
    {
        await worker.PauseAsync();
        Note($"SIGSTOP {worker.Options.Name} (pid {worker.Pid})");
    }

    public async Task ResumeAsync(WorkerProcess worker)
    {
        await worker.ResumeAsync();
        Note($"SIGCONT {worker.Options.Name} (pid {worker.Pid})");
    }

    /// <summary>
    /// SIGTERM and wait. True when it stopped by itself; one that had to be killed, or had already exited before the
    /// signal, counts as a death.
    /// </summary>
    public async Task<bool> StopAsync(WorkerProcess worker)
    {
        // Gone before it was told to stop: an unexpected death, whose unfinished attempts died with it.
        if (worker.HasExited)
        {
            if (_deaths.TrueForAll(x => x.ProcessId != worker.Pid))
            {
                _deaths.Add(new ProcessDeath(worker.Pid, worker.ExitedAt));
            }

            Note($"{worker.Options.Name} (pid {worker.Pid}) had exited by itself before SIGTERM");
            Measure("exited by itself", worker.Options.Name);

            return false;
        }

        var clean = await worker.StopAsync(StopDeadline);
        _stopped.Add(worker.Pid);
        if (!clean)
        {
            _deaths.Add(new ProcessDeath(worker.Pid, DateTime.UtcNow));
        }

        Note(clean ? $"SIGTERM {worker.Options.Name}: stopped" : $"SIGTERM {worker.Options.Name}: did not stop within {StopDeadline.TotalSeconds:F0}s and was killed");

        return clean;
    }

    /// <summary>Whether each named server has beaten at or after <paramref name="since"/> (database clock).</summary>
    public Task<bool> AllBeatSinceAsync(IReadOnlyCollection<string> names, DateTime since) =>
        QueryAsync(async context => await context.Set<Server>()
            .Where(x => names.Contains(x.ServerName))
            .Where(x => x.LastHeartbeatTime >= since)
            .Select(x => x.ServerName)
            .Distinct()
            .CountAsync() == names.Count);

    /// <summary>Log rows of one event type on the given jobs; recovery requeues are the ones with no worker.</summary>
    public Task<int> CountLogsAsync(IReadOnlyCollection<Guid> ids, string eventType, DateTime? since = null)
    {
        var idList = ids.ToArray();

        return QueryAsync(context => context.Set<JobLog>()
            .Where(x => EF.Parameter(idList).Contains(x.JobId))
            .Where(x => x.EventType == eventType)
            .Where(x => since == null || x.Timestamp >= since)
            .CountAsync());
    }

    /// <summary>The first terminal log time among the given jobs at or after <paramref name="since"/>.</summary>
    public Task<DateTime?> FirstTerminalSinceAsync(IReadOnlyCollection<Guid> ids, DateTime since)
    {
        var idList = ids.ToArray();

        return QueryAsync(context => context.Set<JobLog>()
            .Where(x => EF.Parameter(idList).Contains(x.JobId))
            .Where(x => x.EventType == LedgerEventTypes.Completed
                || x.EventType == LedgerEventTypes.Failed
                || x.EventType == LedgerEventTypes.Deleted)
            .Where(x => x.Timestamp >= since)
            .MinAsync(x => (DateTime?)x.Timestamp));
    }

    /// <summary>Lines of a worker's log that contain <paramref name="text"/>, and <paramref name="also"/> when given.</summary>
    public int CountLogLines(WorkerProcess worker, string text, string? also = null)
    {
        using var stream = new FileStream(Path.Combine(Folder, $"{worker.Options.Name}.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var count = 0;
        while (reader.ReadLine() is { } line)
        {
            if (line.Contains(text, StringComparison.Ordinal) && (also is null || line.Contains(also, StringComparison.Ordinal)))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Every worker and worker-group id of each server, mapped to its server name: a claim stamps a job with one of
    /// them (the group's for a dispatcher's claim, a worker's once its handler has the job).
    /// </summary>
    public Task<Dictionary<Guid, string>> OwnersAsync() =>
        QueryAsync(async context =>
        {
            var servers = await context.Set<Server>()
                .AsNoTracking()
                .Select(x => new { x.Id, x.ServerName })
                .ToDictionaryAsync(x => x.Id, x => x.ServerName);
            var workers = await context.Set<Warp.Core.Data.Entities.Worker>()
                .AsNoTracking()
                .Select(x => new { x.Id, x.ServerId })
                .ToListAsync();
            var groups = await context.Set<WorkerGroup>()
                .AsNoTracking()
                .Select(x => new { x.Id, x.ServerId })
                .ToListAsync();

            return workers
                .Concat(groups)
                .Where(x => servers.ContainsKey(x.ServerId))
                .ToDictionary(x => x.Id, x => servers[x.ServerId]);
        });

    /// <summary>Every Processing job and the id it is stamped with.</summary>
    public Task<List<(Guid Id, Guid? Owner)>> ProcessingAsync() =>
        QueryAsync(async context => (await context.Set<Job>()
                .AsNoTracking()
                .Where(x => x.CurrentState == State.Processing)
                .Select(x => new { x.Id, x.CurrentWorkerId })
                .ToListAsync())
            .ConvertAll(x => (x.Id, x.CurrentWorkerId)));

    /// <summary>The Processing jobs claimed by the given worker's server: running there or waiting there to start.</summary>
    public async Task<IReadOnlyList<Guid>> HeldByAsync(WorkerProcess worker)
    {
        var owners = await OwnersAsync();
        var processing = await ProcessingAsync();

        return
        [
            .. processing
                .Where(x => x.Owner is { } owner && owners.TryGetValue(owner, out var name) && string.Equals(name, worker.Options.Name, StringComparison.Ordinal))
                .Select(x => x.Id),
        ];
    }

    /// <summary>
    /// The worker and worker-group ids of the given worker's server. Read them before a graceful stop, which deletes
    /// those rows: <see cref="HeldByIdsAsync"/> then finds what the stop left claimed under them.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> OwnerIdsAsync(WorkerProcess worker) =>
        (await OwnersAsync())
            .Where(x => string.Equals(x.Value, worker.Options.Name, StringComparison.Ordinal))
            .Select(x => x.Key)
            .ToHashSet();

    /// <summary>The Processing jobs stamped with one of the given owner ids.</summary>
    public async Task<IReadOnlyList<Guid>> HeldByIdsAsync(IReadOnlySet<Guid> ownerIds) =>
        [
            .. (await ProcessingAsync())
                .Where(x => x.Owner is { } owner && ownerIds.Contains(owner))
                .Select(x => x.Id),
        ];

    /// <summary>
    /// Publishes <paramref name="perTick"/> jobs every <paramref name="tick"/> until cancelled: a steady stream of
    /// load beside a backlog. Each tick is one committed save, accepted as it commits; the journal gets one line for
    /// the whole stream, written here when it ends.
    /// </summary>
    public async Task StreamAsync<T>(int perTick, TimeSpan tick, string kind, CancellationToken cancellationToken)
        where T : class, Warp.Core.Handlers.IJob, new()
    {
        using var timer = new PeriodicTimer(tick);
        var published = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await PublishAsync<T>(perTick, kind, note: false);
                published += perTick;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The stream ends when the scenario says so.
        }

        Note($"streamed {published} {kind} jobs, {perTick} every {tick.TotalMilliseconds:F0} ms");
    }

    public async Task KillAsync(WorkerProcess worker)
    {
        var diedAt = await worker.KillAsync();
        _deaths.Add(new ProcessDeath(worker.Pid, diedAt));
        Note($"SIGKILL {worker.Options.Name} (pid {worker.Pid})");
    }

    /// <summary>The database's own clock, the one Warp stamps job logs with.</summary>
    // UTC on both providers. SQL Server's datetime2 reads back unspecified, and Warp's UTC converter takes an
    // unspecified parameter for local time, so a comparison with a Warp time column was off by the local offset.
    public async Task<DateTime> DatabaseNowAsync() =>
        DateTime.SpecifyKind(
            await QueryAsync(context => context.Database
                .SqlQueryRaw<DateTime>(SuiteProvider.NowSql(ConnectionString))
                .SingleAsync()),
            DateTimeKind.Utc);

    public Task<int> CountAsync(IReadOnlyCollection<Guid> ids, State state)
    {
        var idList = ids.ToArray();

        return QueryAsync(context => context.Set<Job>()
            .Where(x => EF.Parameter(idList).Contains(x.Id))
            .Where(x => x.CurrentState == state)
            .CountAsync());
    }

    /// <summary>How many of the given jobs are not terminal yet.</summary>
    public Task<int> CountActiveAsync(IReadOnlyCollection<Guid> ids)
    {
        var idList = ids.ToArray();

        return QueryAsync(context => context.Set<Job>()
            .Where(x => EF.Parameter(idList).Contains(x.Id))
            .Where(x => x.CurrentState == State.Enqueued
                || x.CurrentState == State.Processing
                || x.CurrentState == State.Scheduled
                || x.CurrentState == State.Awaiting)
            .CountAsync());
    }

    /// <summary>The latest terminal log time among the given jobs, on the database clock.</summary>
    public Task<DateTime?> LastTerminalAsync(IReadOnlyCollection<Guid> ids)
    {
        var idList = ids.ToArray();

        return QueryAsync(context => context.Set<JobLog>()
            .Where(x => EF.Parameter(idList).Contains(x.JobId))
            .Where(x => x.EventType == LedgerEventTypes.Completed
                || x.EventType == LedgerEventTypes.Failed
                || x.EventType == LedgerEventTypes.Deleted)
            .MaxAsync(x => (DateTime?)x.Timestamp));
    }

    public async Task<T> QueryAsync<T>(Func<FaultContext, Task<T>> query)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FaultContext>();
        if (SuiteProvider.Of(ConnectionString) != SuiteProviderKind.SqlServer)
        {
            return await query(context);
        }

        // On SQL Server a read committed read waits for the row locks of a worker transaction whose reply a fault dropped,
        // until the fault ends. A snapshot read sees what was committed and never waits.
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot);
        var result = await query(context);
        await transaction.CommitAsync();

        return result;
    }

    public async Task WaitUntilAsync(string what, TimeSpan deadline, Func<Task<bool>> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Stopping.ThrowIfCancellationRequested();
            if (watch.Elapsed > deadline)
            {
                throw new TimeoutException($"Timed out after {deadline.TotalSeconds:F0}s waiting for: {what}");
            }

            await Task.Delay(PollInterval, Stopping);
        }

        Note($"reached: {what} ({watch.Elapsed.TotalSeconds:F1}s)");
    }

    /// <summary>
    /// Waits until no accepted job is still active. Returns the ids still active at the deadline (empty when the
    /// trial quiesced), which are liveness failures.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> QuiesceAsync(TimeSpan deadline)
    {
        List<Guid> ids;
        lock (_acceptedLock)
        {
            ids = _accepted.ConvertAll(x => x.Id);
        }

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
        // A process that ended without being told to is a fact of the trial, and its unfinished attempts died with it.
        foreach (var worker in _workers.Where(x => x.HasExited && !_stopped.Contains(x.Pid) && _deaths.TrueForAll(y => y.ProcessId != x.Pid)))
        {
            _deaths.Add(new ProcessDeath(worker.Pid, worker.ExitedAt));
            Note($"{worker.Options.Name} (pid {worker.Pid}) had exited by itself");
            Measure("exited by itself", worker.Options.Name);
        }

        // A worker's final flush needs its database: every relay passes again first.
        foreach (var relay in _relays.Values.Where(x => x.Mode != RelayMode.Pass))
        {
            relay.Set(RelayMode.Pass);
        }

        foreach (var worker in _workers.Where(x => !x.HasExited))
        {
            // A paused process would not see SIGTERM until it runs again.
            await worker.ResumeAsync();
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

    // Every resource is attempted, whatever an earlier one threw, so a failed teardown leaves no process, relay or host
    // of this trial behind for the next one; what failed is thrown together at the end (the trial is then a FAIL).
    public async ValueTask DisposeAsync()
    {
        var errors = new List<Exception>();
        foreach (var worker in _workers)
        {
            await AttemptAsync(errors, () =>
            {
                worker.Dispose();

                return Task.CompletedTask;
            });
        }

        foreach (var relay in _relays.Values)
        {
            await AttemptAsync(errors, () => relay.DisposeAsync().AsTask());
        }

        await AttemptAsync(errors, () => DisposePushHostAsync().AsTask());
        await AttemptAsync(errors, () => _host.StopAsync());
        await AttemptAsync(errors, () =>
        {
            _host.Dispose();

            return Task.CompletedTask;
        });

        if (errors.Count > 0)
        {
            throw new AggregateException("The trial's teardown failed", errors);
        }
    }

    private static async Task AttemptAsync(List<Exception> errors, Func<Task> dispose)
    {
        try
        {
            await dispose();
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
    }

    private Task<List<Guid>> ActiveAsync(List<Guid> ids)
    {
        var idList = ids.ToArray();

        return QueryAsync(context => context.Set<Job>()
            .Where(x => EF.Parameter(idList).Contains(x.Id))
            .Where(x => x.CurrentState == State.Enqueued
                || x.CurrentState == State.Processing
                || x.CurrentState == State.Scheduled
                || x.CurrentState == State.Awaiting)
            .Select(x => x.Id)
            .ToListAsync());
    }
}
