using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>The limit a holder scenario's jobs run under.</summary>
public enum HolderLimit
{
    /// <summary><c>[Mutex]</c>, Skip mode: one at a time, a second refused.</summary>
    Mutex = 1,

    /// <summary><c>[Semaphore]</c> of two slots, Wait mode: a third requeued until a slot is free.</summary>
    Semaphore = 2,

    /// <summary><c>[RateLimit]</c> of one start per window, Wait mode.</summary>
    Rate = 3,
}

/// <summary>What happens to the process holding the limit.</summary>
public enum HolderFault
{
    /// <summary>SIGKILL: its sockets close with it.</summary>
    Kill = 1,

    /// <summary>SIGSTOP until recovery has had its chance, then SIGCONT: its sockets stay open, it says nothing.</summary>
    Pause = 2,

    /// <summary>
    /// Its relay discards everything it sends to the database, sockets open: the database never hears from it again
    /// until the relay passes, and nothing closes its sessions.
    /// </summary>
    Cut = 3,
}

/// <summary>
/// Scenario L: a limit across its holder's death. Mutexes and semaphores hold a database session lock while the
/// handler runs (a rate limit only while it takes a token), which the database frees when the session ends; a
/// killed process ends it, a paused or cut-off one does not. One worker runs every slot of a limit (one mutex job, two
/// semaphore jobs, one rate-limited job), held at the gate; two more workers wait. The holder is killed, paused or cut
/// off; once recovery has taken its jobs back the other workers' gates open, and the fault lasts until each held job
/// has ended or run elsewhere, or a bound has passed (then the paused one resumes, the cut one's relay passes, and every
/// gate opens). Before the fault, one more job under the same key (the contender) is published for the other workers:
/// it must be refused while the holder runs every slot (a mutex deletes it, a semaphore hands it back, a rate limit
/// reschedules it), which proves the limit was live; the trial is MISSED otherwise.
/// <para>
/// Must hold: L16, never more live attempts under one key than its limit (a paused attempt is live; a killed one ends
/// when its process died); every held job ends Completed, none Deleted or Failed because the gone holder still held
/// the key. Reported per variant: whether the slot came back while the fault lasted, when recovery took the jobs
/// back, how long each recovered job waited for its slot, and how the jobs ended. The contender counts towards the
/// limit like the held jobs, and ends as its limit's policy ends a refused job (a mutex's Deleted, the others
/// Completed once a slot is free).
/// </para>
/// </summary>
public sealed class LimitHolderScenario(HolderLimit limit, HolderFault fault) : IScenario
{
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(10);

    // Warp keeps no admission time per job: a start recorded this soon after a rate window opens may have been
    // admitted, and charged, at the end of the window before.
    private static readonly TimeSpan BoundarySlack = TimeSpan.FromSeconds(1);

    public string Name => $"holder-{limit.ToString().ToLowerInvariant()}-{fault.ToString().ToLowerInvariant()}";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question =>
        $"When the process holding a {limit} {Verb}, is the limit still kept and does its job still complete once?";

    private string Verb => fault switch
    {
        HolderFault.Kill => "is killed",
        HolderFault.Pause => "is paused past its keep-alive",
        _ => "is cut off from the database",
    };

    private int Slots => limit == HolderLimit.Semaphore ? LimitKeys.SemaphoreSlots : 1;

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var extras = new WorkerExtras { Limits = true };
        var holder = await trial.StartWorkerAsync("w1", Slots, relayed: fault == HolderFault.Cut, configure: x => x with { Extras = extras });
        var held = await PublishAsync(trial, Slots);
        await trial.WaitUntilAsync(
            $"{Slots} held attempts running on w1",
            TimeSpan.FromSeconds(30),
            async () => await trial.Effects.CountRunningAsync(Kind, holder.Pid) == Slots
                && await trial.CountAsync(held, State.Processing) == Slots);

        // Published before the other workers start, so their first claim takes it: an idle worker's polling backs off
        // (up to 30 s), which could carry a rate limit's contender into the next window. w1 has no free worker to take it.
        var contender = (await PublishAsync(trial, 1))[0];
        var w2 = await trial.StartWorkerAsync("w2", 2, configure: x => x with { Extras = extras });
        var w3 = await trial.StartWorkerAsync("w3", 2, configure: x => x with { Extras = extras });
        var limitLive = await ContenderRefusedAsync(trial, contender);
        trial.Measure("contender refused while w1 held every slot", limitLive ? "yes" : "no");

        var faultAt = await trial.DatabaseNowAsync();
        await StrikeAsync(trial, holder);
        trial.Gate.OpenFor(w2.Pid);
        trial.Gate.OpenFor(w3.Pid);
        trial.Note("gates of w2 and w3 opened; w1's stays shut");

        // While the fault lasts: each held job ends, or runs on another worker, or the bound passes.
        var bound = SuiteTimings.RecoveryBound + Margin + (limit == HolderLimit.Rate ? TimeSpan.FromSeconds(LimitKeys.RateWindowSeconds) : TimeSpan.Zero);
        var settled = await SettledAsync(trial, held, holder, bound);
        var endedAt = DateTime.UtcNow;
        trial.Measure("settled while the fault lasted", settled ? "yes" : $"no, after {bound.TotalSeconds:F0} s");
        await EndAsync(trial, holder);
        trial.Gate.Open();
        trial.Note("gate opened");

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30));
        await MeasureAsync(trial, held, holder, faultAt, endedAt);
        var ambiguous = limit == HolderLimit.Rate ? await AmbiguousWindowsAsync(trial, [.. held, contender]) : 0;
        if (ambiguous > 0)
        {
            trial.Measure("rate: boundary-ambiguous windows", ambiguous);
            trial.Note("a rate window is over its limit only by starts in its first second: inconclusive, the trial is MISSED");
        }

        var expected = held
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Faulted))
            // w1's fault cannot reach the contender (w1 is pinned, no prefetch): Faulted only so its policy refusals
            // are not read as touched; no recovery requeue, and a handler run only where the limit lets it run.
            .Append(new ExpectedJob(
                contender,
                limit == HolderLimit.Mutex ? State.Deleted : State.Completed,
                JobExposure.Faulted,
                ExactRequeues: 0,
                ExactAttempts: limit == HolderLimit.Mutex ? 0 : 1))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: fault != HolderFault.Kill, PolicyRequeuesAllowed: true),
            stuck,
            await trial.LastTerminalAsync(held) - faultAt,
            Landing.Checked(limitLive && ambiguous == 0),
            AfterStop: () => CheckAsync(trial, held, [.. held, contender]));
    }

    private string Kind => limit switch
    {
        HolderLimit.Mutex => LimitKeys.Mutex,
        HolderLimit.Semaphore => LimitKeys.Semaphore,
        _ => LimitKeys.Rate,
    };

    private Task<IReadOnlyList<Guid>> PublishAsync(Trial trial, int count) => limit switch
    {
        HolderLimit.Mutex => trial.PublishAsync<MutexHeldJob>(count, Kind),
        HolderLimit.Semaphore => trial.PublishAsync<SemaphoreHeldJob>(count, Kind),
        _ => trial.PublishAsync<RateHeldJob>(count, Kind),
    };

    // The limit is live when the contender is refused without its handler starting: Deleted (a mutex's Skip), or put
    // back by the worker that claimed it (Enqueued by a semaphore's Wait, Scheduled by a rate limit's). A start is a
    // limit breach, which L16 reports; either way the wait ends.
    private static async Task<bool> ContenderRefusedAsync(Trial trial, Guid contender)
    {
        var started = false;
        var refused = false;
        try
        {
            await trial.WaitUntilAsync(
                "the contender refused while w1 held every slot",
                TimeSpan.FromSeconds(30),
                async () =>
                {
                    started = (await trial.Effects.ReadAttemptsAsync()).Any(x => x.JobId == contender);
                    refused = await trial.QueryAsync(context => context.Set<JobLog>()
                        .AsNoTracking()
                        .Where(x => x.JobId == contender)
                        .Where(x => x.WorkerId != null)
                        .Where(x => x.EventType == LedgerEventTypes.Deleted
                            || x.EventType == LedgerEventTypes.Enqueued
                            || x.EventType == LedgerEventTypes.Scheduled)
                        .AnyAsync());

                    return started || refused;
                });
        }
        catch (TimeoutException ex)
        {
            trial.Note($"{ex.Message}: the limit was not shown live, the fault missed");

            return false;
        }

        if (started)
        {
            trial.Note("the contender started while w1 held every slot");
        }

        return refused && !started;
    }

    private async Task StrikeAsync(Trial trial, WorkerProcess holder)
    {
        switch (fault)
        {
            case HolderFault.Kill:
                await trial.KillAsync(holder);
                break;
            case HolderFault.Pause:
                await trial.PauseAsync(holder);
                break;
            default:
                trial.SetRelay(holder, RelayMode.DropToDatabase);
                break;
        }
    }

    private async Task EndAsync(Trial trial, WorkerProcess holder)
    {
        if (fault == HolderFault.Pause)
        {
            await trial.ResumeAsync(holder);
        }
        else if (fault == HolderFault.Cut)
        {
            trial.SetRelay(holder, RelayMode.Pass);
        }
    }

    // A deadline passing here is what the variant is measuring, not a harness error: it is reported, then the fault ends.
    private static async Task<bool> SettledAsync(Trial trial, IReadOnlyList<Guid> held, WorkerProcess holder, TimeSpan bound)
    {
        try
        {
            await trial.WaitUntilAsync(
                "each held job ended or ran on another worker",
                bound,
                async () =>
                {
                    var elsewhere = (await trial.Effects.ReadAttemptsAsync())
                        .Where(x => held.Contains(x.JobId))
                        .Where(x => x.ProcessId != holder.Pid)
                        .Select(x => x.JobId)
                        .ToHashSet();
                    var terminal = await trial.QueryAsync(context => context.Set<Warp.Core.Entities.Job>()
                        .Where(x => held.Contains(x.Id))
                        .Where(x => x.CurrentState == State.Completed || x.CurrentState == State.Failed || x.CurrentState == State.Deleted)
                        .Select(x => x.Id)
                        .ToListAsync());

                    return held.All(x => elsewhere.Contains(x) || terminal.Contains(x));
                });

            return true;
        }
        catch (TimeoutException ex)
        {
            trial.Note($"bound passed with the fault still on: {ex.Message}");

            return false;
        }
    }

    private async Task MeasureAsync(Trial trial, IReadOnlyList<Guid> held, WorkerProcess holder, DateTime faultAt, DateTime endedAt)
    {
        var attempts = await trial.Effects.ReadAttemptsAsync();
        var recovered = await trial.QueryAsync(context => context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => held.Contains(x.JobId))
            .Where(x => x.EventType == LedgerEventTypes.Requeued)
            .Where(x => x.WorkerId == null)
            .Select(x =>
                new
                {
                    x.JobId,
                    x.Timestamp,
                })
            .ToListAsync());
        var states = await trial.QueryAsync(context => context.Set<Warp.Core.Entities.Job>()
            .AsNoTracking()
            .Where(x => held.Contains(x.Id))
            .Select(x => x.CurrentState)
            .ToListAsync());
        trial.Measure("held jobs ended", string.Join(" ", states.GroupBy(x => x).Select(x => $"{x.Key} {x.Count()}")));
        if (recovered.Count == 0)
        {
            trial.Measure("recovered after", "never");

            return;
        }

        trial.Measure("recovered after", recovered.Min(x => x.Timestamp) - faultAt);
        var elsewhere = attempts
            .Where(x => held.Contains(x.JobId))
            .Where(x => x.ProcessId != holder.Pid)
            .ToList();
        trial.Measure("slot back while the fault lasted", elsewhere.Any(x => x.StartedAt <= endedAt) ? "yes" : "no");

        // Recovery stamps the database clock and attempts the host's: same machine, so a few milliseconds apart at most.
        var waits = recovered.ConvertAll(x => WaitedFor(elsewhere, x.JobId, x.Timestamp));
        if (waits.Any(x => x is null))
        {
            trial.Measure("recovered job waited for its slot", "never ran elsewhere");
        }
        else
        {
            trial.Measure("recovered job waited for its slot", waits.Max());
        }

        if (limit == HolderLimit.Rate)
        {
            var starts = attempts
                .Where(x => held.Contains(x.JobId))
                .Select(x => x.StartedAt)
                .Order()
                .ToList();
            trial.Measure("rate: most starts in one window", starts.Count == 0 ? 0 : starts.GroupBy(RateWindowOf).Max(x => x.Count()));
        }
    }

    // Rate windows over the limit only when the starts in their first second are counted.
    private async Task<int> AmbiguousWindowsAsync(Trial trial, IReadOnlyList<Guid> underKey) =>
        (await trial.Effects.ReadAttemptsAsync())
            .Where(x => underKey.Contains(x.JobId))
            .GroupBy(x => RateWindowOf(x.StartedAt))
            .Count(x => x.Count() > Slots && x.Count(y => y.StartedAt - x.Key >= BoundarySlack) <= Slots);

    // The limiter's fixed windows start on the UTC tick grid of their length, not at a key's first use.
    private static DateTime RateWindowOf(DateTime start)
    {
        var ticks = TimeSpan.FromSeconds(LimitKeys.RateWindowSeconds).Ticks;

        return new DateTime(start.Ticks / ticks * ticks, DateTimeKind.Utc);
    }

    private static TimeSpan? WaitedFor(List<HandlerAttempt> elsewhere, Guid job, DateTime since)
    {
        var starts = elsewhere
            .Where(x => x.JobId == job)
            .Where(x => x.StartedAt >= since)
            .ToList();

        return starts.Count == 0 ? null : starts.Min(x => x.StartedAt) - since;
    }

    // The held jobs must not be refused for good; every job under the key, the contender too, counts towards the limit.
    private async Task<IReadOnlyList<LedgerViolation>> CheckAsync(Trial trial, IReadOnlyList<Guid> held, IReadOnlyList<Guid> underKey)
    {
        var violations = new List<LedgerViolation>();
        var states = await trial.QueryAsync(context => context.Set<Warp.Core.Entities.Job>()
            .AsNoTracking()
            .Where(x => held.Contains(x.Id))
            .Select(x =>
                new
                {
                    x.Id,
                    x.CurrentState,
                })
            .ToListAsync());
        foreach (var refused in states.Where(x => x.CurrentState is State.Deleted or State.Failed))
        {
            violations.Add(new LedgerViolation("L16", refused.Id, $"a held job ended {refused.CurrentState} after its holder was {fault.ToString().ToLowerInvariant()}: the key was still held for it"));
        }

        if (limit == HolderLimit.Rate)
        {
            // Starts on the attempt clock, the limiter's on the host's: same machine, so a start within a few
            // milliseconds of a window's edge could be counted in its neighbour. None has been seen near one.
            // A window over its limit only by starts in its first second is inconclusive (MISSED), not a breach.
            var crowded = (await trial.Effects.ReadAttemptsAsync())
                .Where(x => underKey.Contains(x.JobId))
                .GroupBy(x => RateWindowOf(x.StartedAt))
                .Where(x => x.Count(y => y.StartedAt - x.Key >= BoundarySlack) > Slots);
            foreach (var window in crowded)
            {
                violations.Add(new LedgerViolation("L16", window.First().JobId, $"{window.Count()} starts under {Kind} in the window from {window.Key:HH:mm:ss}, its limit is {Slots}"));
            }

            return violations;
        }

        // Live windows: start to finish, or to the death of its process; a paused attempt is live until it finishes.
        var deaths = trial.Deaths
            .GroupBy(x => x.ProcessId)
            .ToDictionary(x => x.Key, x => x.Min(y => y.DiedAt));
        var windows = (await trial.Effects.ReadAttemptsAsync())
            .Where(x => underKey.Contains(x.JobId))
            .Select(x => (x.JobId, x.StartedAt, End: x.FinishedAt ?? deaths.GetValueOrDefault(x.ProcessId, DateTime.MaxValue)))
            .ToList();
        foreach (var start in windows)
        {
            var live = windows.Count(x => x.StartedAt <= start.StartedAt && x.End > start.StartedAt);
            if (live > Slots)
            {
                violations.Add(new LedgerViolation("L16", start.JobId, $"{live} live attempts under {Kind} at {start.StartedAt:HH:mm:ss.fff}, its limit is {Slots}"));
            }
        }

        return violations;
    }
}
