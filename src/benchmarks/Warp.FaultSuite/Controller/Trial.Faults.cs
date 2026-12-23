using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;
using Warp.FaultSuite.Scenarios;

namespace Warp.FaultSuite.Controller;

/// <summary>A kill that aimed at a server task's unit of work: who was killed, when, and the rows it was writing.</summary>
public sealed record TaskKill(WorkerProcess Worker, DateTime KilledAt, IReadOnlyList<Guid> Writing, string Lease);

// The trial's parts for parents, server tasks and scenario checks.
public sealed partial class Trial
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(5);

    private long _deadlocksAtStart;
    private long _deadlocksBeforeRestarts;

    /// <summary>Publishes messages in one committed save; only then are their ids accepted.</summary>
    public async Task<IReadOnlyList<Guid>> PublishMessagesAsync<T>(int count, string kind)
        where T : class, Warp.Core.Handlers.IMessage, new()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
        var ids = new List<Guid>(count);
        for (var i = 0; i < count; i++)
        {
            ids.Add(await publisher.Publish(new T()));
        }

        await publisher.SaveChangesAsync();
        Accept(ids, kind);
        Note($"published {count} {kind} messages");

        return ids;
    }

    /// <summary>Publishes jobs to one queue in one committed save; only then are their ids accepted.</summary>
    public async Task<IReadOnlyList<Guid>> PublishToQueueAsync<T>(int count, string queue, string kind)
        where T : class, Warp.Core.Handlers.IJob, new()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
        var ids = new List<Guid>(count);
        for (var i = 0; i < count; i++)
        {
            ids.Add(await publisher.Enqueue(new T(), queue));
        }

        await publisher.SaveChangesAsync();
        Accept(ids, kind);
        Note($"published {count} {kind} jobs to queue {queue}");

        return ids;
    }

    /// <summary>
    /// Publishes <paramref name="batches"/> batches of <paramref name="items"/> jobs each, every batch with a continuation
    /// batch of one job, in one committed save. Returns the batch ids and the continuation ids.
    /// </summary>
    public async Task<(IReadOnlyList<Guid> Batches, IReadOnlyList<Guid> Continuations)> PublishBatchesAsync<TItem, TFollowUp>(int batches, int items, string kind)
        where TItem : class, Warp.Core.Handlers.IJob, new()
        where TFollowUp : class, Warp.Core.Handlers.IJob, new()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IBatchPublisher>();
        var batchIds = new List<Guid>(batches);
        var continuationIds = new List<Guid>(batches);
        for (var i = 0; i < batches; i++)
        {
            var batch = await publisher.StartNew(Enumerable.Range(0, items).Select(_ => new TItem()).ToList());
            batchIds.Add(batch);
            continuationIds.Add(await publisher.ContinueBatchWith([new TFollowUp()], batch));
        }

        await publisher.SaveChangesAsync();
        Accept([.. batchIds, .. continuationIds], kind);
        Note($"published {batches} {kind} batches of {items} jobs, each with a continuation of one job");

        return (batchIds, continuationIds);
    }

    /// <summary>Schedules jobs for <paramref name="dueAt"/> (UTC, database clock) in one committed save; only then are their ids accepted.</summary>
    public async Task<IReadOnlyList<Guid>> ScheduleAsync<T>(int count, DateTime dueAt, string kind)
        where T : class, Warp.Core.Handlers.IJob, new()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
        var ids = new List<Guid>(count);
        for (var i = 0; i < count; i++)
        {
            ids.Add(await publisher.Schedule(new T(), dueAt));
        }

        await publisher.SaveChangesAsync();
        Accept(ids, kind);
        Note($"scheduled {count} {kind} jobs for {dueAt:HH:mm:ss.fff}");

        return ids;
    }

    /// <summary>Registers (or updates) a recurring definition through the application's own publisher.</summary>
    public async Task RegisterRecurringAsync<T>(string name, string cron)
        where T : class, Warp.Core.Handlers.IJob, new()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRecurringJobPublisher>().AddOrUpdateRecurringJob(new T(), name, cron);
    }

    /// <summary>Disables recurring definitions, as an operator would from the dashboard: they stop firing.</summary>
    public async Task DisableRecurringAsync(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            // A scheduler pass that fires the definition claims its Version, so a disable that read it first loses its
            // save; it is tried again from a fresh scope until it lands or the deadline passes.
            var conflicts = 0;
            await WaitUntilAsync($"recurring definition {name} disabled", TimeSpan.FromSeconds(30), async () =>
            {
                await using var scope = _host.Services.CreateAsyncScope();
                try
                {
                    await scope.ServiceProvider.GetRequiredService<Warp.Core.Services.IRecurringJobService>().DisableRecurringJob(name);

                    return true;
                }
                catch (DbUpdateConcurrencyException)
                {
                    conflicts++;

                    return false;
                }
            });
            if (conflicts > 0)
            {
                Note($"recurring definition {name}: {conflicts} disable attempts lost to a scheduler pass");
            }
        }

        Note("recurring definitions disabled");
    }

    /// <summary>The run's database container, which a database fault restarts; set by the runner.</summary>
    public SuiteDatabase? Database { get; set; }

    /// <summary>
    /// Kills the database container (SIGKILL: a crash, so what survives is what was committed to disk), keeps it down
    /// until <paramref name="down"/> has passed since the kill, starts it again and returns once the controller's own
    /// queries answer. Returns the time the database was unreachable to the controller (from the kill to its first
    /// answer), on the controller's clock: the database's is not there to read.
    /// </summary>
    public async Task<TimeSpan> RestartDatabaseAsync(TimeSpan down)
    {
        var database = Database ?? throw new InvalidOperationException("The trial has no database container to restart.");
        // A restart resets the database's deadlock count (PostgreSQL's statistics too, after a crash): keep what this
        // trial counted so far and count again from the restart. A deadlock in the instant before the kill is lost.
        _deadlocksBeforeRestarts += await DeadlocksAsync() - _deadlocksAtStart;
        var watch = Stopwatch.StartNew();
        await database.KillAsync();
        Note($"database container: killed ({watch.Elapsed.TotalSeconds:F1} s)");
        await WaitUntilAsync($"the database down for {down.TotalSeconds:F0} s", down + TimeSpan.FromSeconds(30), () => Task.FromResult(watch.Elapsed >= down));
        await database.StartAgainAsync();
        Note($"database container: started ({watch.Elapsed.TotalSeconds:F1} s)");
        await WaitUntilAsync("the database answers the controller again", TimeSpan.FromSeconds(60), AnswersAsync);
        var outage = watch.Elapsed;
        _deadlocksAtStart = await DeadlocksAsync();
        Measure("database down", outage);

        return outage;
    }

    // The controller's pooled connections died with the database; a failed open or a dead pooled connection is cleared
    // and tried again.
    private async Task<bool> AnswersAsync()
    {
        try
        {
            await DatabaseNowAsync();

            return true;
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException or TimeoutException)
        {
            SuiteProvider.ClearPools();

            return false;
        }
    }

    /// <summary>Every worker process the trial started, live or not.</summary>
    public IReadOnlyList<WorkerProcess> Workers => _workers;

    /// <summary>The live worker process named <paramref name="name"/>, if the trial started one.</summary>
    public WorkerProcess? WorkerNamed(string name) =>
        _workers.LastOrDefault(x => string.Equals(x.Options.Name, name, StringComparison.Ordinal) && !x.HasExited);

    /// <summary>
    /// Kills the server holding <paramref name="task"/>'s lease at a moment when an open transaction is writing rows of
    /// <paramref name="kind"/> that still read <paramref name="state"/>: inside that task's unit of work, as seen from
    /// outside. Returns null when that moment did not come before the deadline (nothing was killed). Whether the kill
    /// fell inside the unit of work is decided afterwards from what became of the rows it was writing; the moment
    /// can pass between the look and the kill.
    /// </summary>
    public async Task<TaskKill?> KillWhileWritingAsync(string task, JobKind kind, State state, TimeSpan deadline)
    {
        var kill = await KillOnLookAsync(task, $"{kind} rows", deadline, async probe =>
        {
            var (ids, holder) = await probe.InFlightAsync(task, kind, state);

            return (ids, ids.Count, holder);
        });

        return kill is { } found ? new TaskKill(found.Worker, found.KilledAt, found.Seen, await RecoveryLeaseAsync()) : null;
    }

    /// <summary>
    /// As <see cref="KillWhileWritingAsync"/>, for the recurring scheduler: kills the holder of its lease while an open
    /// transaction is rewriting recurring definitions (firing them). Returns the definitions and their committed next
    /// run, the occurrence that pass was firing.
    /// </summary>
    public async Task<(WorkerProcess Worker, DateTime KilledAt, IReadOnlyList<(int Id, DateTime? NextExecution)> Firing)?> KillWhileFiringAsync(string task, TimeSpan deadline) =>
        await KillOnLookAsync(task, "recurring definitions", deadline, async probe =>
        {
            var (rows, holder) = await probe.InFlightDefinitionsAsync(task);

            return (rows, rows.Count, holder);
        });

    // Looks every few milliseconds; the first look that sees rows being written while a live worker of the trial holds the
    // task's lease kills that worker at once.
    private async Task<(WorkerProcess Worker, DateTime KilledAt, T Seen)?> KillOnLookAsync<T>(
        string task,
        string what,
        TimeSpan deadline,
        Func<WriteProbe, Task<(T Seen, int Count, string? Holder)>> look)
    {
        await using var probe = await QueryAsync(context => WriteProbe.OpenAsync(ConnectionString, context));
        var watch = Stopwatch.StartNew();
        var looks = 0;
        var seen = 0;
        while (watch.Elapsed < deadline)
        {
            looks++;
            var (rows, count, holder) = await look(probe);
            if (count > 0)
            {
                seen++;
            }

            if (count > 0 && holder is not null && WorkerNamed(holder) is { } worker)
            {
                FastSignal.Kill(worker.Pid);
                await KillAsync(worker);

                // Read after the kill, so the look and the kill are as close as they can be. A write the dying unit of
                // work committed is stamped before the kill, and so before this; a rewrite by another server waits for
                // the lease to lapse, seconds after it.
                var killedAt = await DatabaseNowAsync();
                Note($"{task}: {holder} held the lease while an open transaction wrote {count} {what} (look {looks}, {watch.Elapsed.TotalSeconds:F1} s)");

                return (worker, killedAt, rows);
            }

            await Task.Delay(ProbeInterval, Stopping);
        }

        Note($"{task}: no open transaction writing {what} under a live lease holder in {looks} looks over {deadline.TotalSeconds:F0} s ({seen} looks saw rows written)");

        return null;
    }

    /// <summary>
    /// Waits until none of the given rows is active; a liveness failure lists the ones still active at the deadline.
    /// For rows the trial did not accept itself (a parent's children), which <see cref="QuiesceAsync"/> does not see.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> QuiesceRowsAsync(IReadOnlyList<Guid> ids, string what, TimeSpan deadline)
    {
        try
        {
            await WaitUntilAsync(what, deadline, async () => await CountActiveAsync(ids) == 0);

            return [];
        }
        catch (TimeoutException)
        {
            return await ActiveAsync([.. ids]);
        }
    }

    /// <summary>
    /// After a transient fault, proves the faulted worker is healthy: it runs a new job (published now, accepted, a
    /// probe) and then stops by itself on SIGTERM with exit code 0, leaving no job claimed under its name for recovery
    /// to take back. Returns the probe's id, for the scenario's expected jobs, and one F1 violation per failed check.
    /// Call it once every faulted job is terminal, with the worker the only one running.
    /// </summary>
    public async Task<(Guid Probe, IReadOnlyList<LedgerViolation> Findings)> ProveHealthyAsync(WorkerProcess worker)
    {
        var name = worker.Options.Name;
        var findings = new List<LedgerViolation>();
        var probe = (await PublishAsync<ShortJob>(1, AttemptKinds.Probe))[0];
        try
        {
            await WaitUntilAsync($"{name} ran a new job after the fault", TimeSpan.FromSeconds(30), async () => await CountAsync([probe], State.Completed) == 1);
        }
        catch (TimeoutException ex)
        {
            findings.Add(new LedgerViolation("F1", probe, ex.Message));
        }

        var ranOn = (await Effects.ReadAttemptsAsync())
            .Where(x => x.JobId == probe)
            .Select(x => x.ProcessId)
            .ToList();
        if (!ranOn.Contains(worker.Pid))
        {
            findings.Add(new LedgerViolation("F1", probe, $"the probe job did not run on {name} (attempts on pids: {string.Join(", ", ranOn)})"));
        }

        // Read before the stop: a graceful stop deletes the worker rows that map a claim to this worker.
        var owners = await OwnerIdsAsync(worker);
        var stopped = await StopAsync(worker);
        if (!stopped || worker.ExitCode != 0)
        {
            findings.Add(new LedgerViolation("F1", null, $"{name} did not stop clean on SIGTERM: {(stopped ? $"exit code {worker.ExitCode}" : "killed at the deadline or gone before")}"));
        }

        var held = await HeldByIdsAsync(owners);
        if (held.Count > 0)
        {
            findings.Add(new LedgerViolation("F1", held[0], $"{name} stopped with {held.Count} jobs still claimed under its name"));
        }

        Measure("healthy after fault", findings.Count == 0 ? "yes" : "no");

        return (probe, findings);
    }

    /// <summary>Every row under the given parents, at any depth.</summary>
    public async Task<List<TreeRow>> DescendantsAsync(IEnumerable<Guid> parents)
    {
        var rows = await QueryAsync(context => ParentLedger.ReadTreeAsync(context));

        return ParentLedger.Descendants(rows, parents);
    }

    /// <summary>
    /// The trial's verdict from the database and the effect store: the job rules over every accepted job and every
    /// child of an accepted parent, the parent rules over the parents, and the scenario's own checks.
    /// </summary>
    public async Task<(LedgerSnapshot Snapshot, LedgerResult Result)> CheckAsync(ScenarioRun run)
    {
        var snapshot = await QueryAsync(context => LedgerReader.ReadAsync(context));
        var attempts = await Effects.ReadAttemptsAsync();
        var jobs = run.Expected;
        var extra = new List<LedgerViolation>();
        var jobSnapshot = snapshot;
        if (run.Parents is { } plan)
        {
            var tree = await QueryAsync(context => ParentLedger.ReadTreeAsync(context));
            var parentIds = plan.Parents
                .Select(x => x.Id)
                .ToHashSet();
            var dead = _deaths
                .Select(x => x.ProcessId)
                .ToHashSet();
            var faulted = attempts
                .Where(x => dead.Contains(x.ProcessId))
                .Select(x => x.JobId)
                .Concat(plan.Faulted)
                .ToHashSet();
            var descendants = ParentLedger.Descendants(tree, parentIds);
            var parents = descendants
                .Where(x => x.Kind != JobKind.Job)
                .Select(x => x.Id)
                .Concat(parentIds)
                .ToHashSet();
            var children = descendants
                .Where(x => x.Kind == JobKind.Job)
                .Select(x => new ExpectedJob(x.Id, plan.ChildState, faulted.Contains(x.Id) ? JobExposure.Faulted : JobExposure.Untouched))
                .ToList();
            jobs = [.. jobs, .. children];

            // The job rules see the children; the parents, which no handler runs, are the parent rules' alone.
            jobSnapshot = snapshot with
            {
                Jobs = [.. snapshot.Jobs.Where(x => !parents.Contains(x.Id))],
                Logs = [.. snapshot.Logs.Where(x => !parents.Contains(x.JobId))],
            };
            extra.AddRange(ParentLedger.Evaluate(plan.Parents, tree, snapshot.Logs));
            var stray = parents.Count(x => !parentIds.Contains(x));
            Note($"ledger: {plan.Parents.Count} parents, {children.Count} child jobs, {stray} nested parents not declared");
        }

        if (run.AfterStop is { } check)
        {
            extra.AddRange(await check());
        }

        // A deadlock the deadlock retry absorbed changes no outcome, so only this count shows a lock-order regression.
        // A trial's database is fresh, and every worker has stopped and flushed its statistics by now.
        var deadlocks = _deadlocksBeforeRestarts + await DeadlocksAsync() - _deadlocksAtStart;
        Measure("deadlocks", deadlocks);
        if (run.Rules.Control && deadlocks > 0)
        {
            extra.Add(new LedgerViolation("D1", null, $"{deadlocks} database deadlocks in the control trial"));
        }

        var result = LedgerCheck.Evaluate(jobSnapshot, new LedgerInput(jobs, attempts, _deaths, run.Rules));

        return (snapshot, result with { Violations = [.. result.Violations, .. extra] });
    }

    /// <summary>Reads the database's deadlock count before the trial starts; the trial reports what it adds.</summary>
    public async Task MarkDeadlocksAsync() => _deadlocksAtStart = await DeadlocksAsync();

    /// <summary>Accepts jobs a worker process created (the bridge's), once the controller has read their rows.</summary>
    public void AcceptCreated(IEnumerable<Guid> ids, string kind) => Accept(ids, kind);

    private Task<long> DeadlocksAsync() =>
        QueryAsync(context => context.Database
            .SqlQueryRaw<long>(SuiteProvider.DeadlocksSql(ConnectionString))
            .SingleAsync());

    private void Accept(IEnumerable<Guid> ids, string kind)
    {
        lock (_acceptedLock)
        {
            _accepted.AddRange(ids.Select(x => (x, kind)));
        }
    }
}
