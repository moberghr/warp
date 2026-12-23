using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// No fault. Two idle processes of four workers each, at one prefetch depth, get a burst of one-second jobs smaller
/// than one process's workers plus its prefetch, then a trickle of one a second. The controller samples which
/// process holds each Processing job every tenth of a second, so it sees when a job was claimed and where; the
/// handlers record when it started. Reported: jobs run per process, the longest a job waited claimed but not
/// started, and the longest it waited so while the other process had a worker free. Every job must end exactly
/// once, untouched.
/// </summary>
public sealed class PrefetchShareScenario(int prefetch) : IScenario
{
    private const int Burst = 10;
    private const int Trickle = 60;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(20);

    public string Name => $"prefetch-share-{prefetch}";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => $"At prefetch {prefetch} with no fault, how is load shared between two processes, and how long does a claimed job wait on one while the other has a free worker?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", PrefetchMeasures.Workers, prefetch: prefetch);
        var w2 = await trial.StartWorkerAsync("w2", PrefetchMeasures.Workers, prefetch: prefetch);

        using var sampling = new CancellationTokenSource();
        var claims = new Dictionary<Guid, (DateTime At, string Server)>();
        var sampler = SampleAsync(trial, claims, sampling.Token);
        IReadOnlyList<Guid> stuck;
        try
        {
            await trial.PublishAsync<SlowJob>(Burst, AttemptKinds.Load);
            using (var trickling = new CancellationTokenSource(TimeSpan.FromSeconds(Trickle) - (SampleInterval / 2)))
            {
                await trial.StreamAsync<SlowJob>(1, TimeSpan.FromSeconds(1), AttemptKinds.Load, trickling.Token);
            }

            stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(90));
        }
        finally
        {
            // Also when the load or the quiesce fails: the sampler must not outlive the trial it reads.
            await sampling.CancelAsync();
            await sampler;
        }

        var attempts = await trial.Effects.ReadAttemptsAsync();
        var pids = new Dictionary<string, int>(StringComparer.Ordinal) { ["w1"] = w1.Pid, ["w2"] = w2.Pid };
        trial.Measure("jobs on w1", attempts.Count(x => x.ProcessId == w1.Pid));
        trial.Measure("jobs on w2", attempts.Count(x => x.ProcessId == w2.Pid));

        var waits = new List<TimeSpan>();
        var waitsWhileOtherFree = new List<TimeSpan>();
        foreach (var (jobId, claim) in claims)
        {
            var start = attempts
                .Where(x => x.JobId == jobId)
                .Where(x => x.ProcessId == pids[claim.Server])
                .Min(x => (DateTime?)x.StartedAt);
            if (start is not { } startedAt || startedAt <= claim.At)
            {
                continue;
            }

            waits.Add(startedAt - claim.At);
            var other = pids.Single(x => !string.Equals(x.Key, claim.Server, StringComparison.Ordinal)).Value;
            waitsWhileOtherFree.Add(FreeTime(attempts, other, claim.At, startedAt));
        }

        trial.Measure("claims seen", claims.Count);
        trial.Measure("claimed wait max", PrefetchMeasures.Max(waits));
        trial.Measure("claimed wait while other free max", PrefetchMeasures.Max(waitsWhileOtherFree));
        trial.Measure("jobs that waited while other free > 0.5 s", waitsWhileOtherFree.Count(x => x > TimeSpan.FromSeconds(0.5)));

        var expected = trial.Accepted
            .Select(x => new ExpectedJob(x.Id, Warp.Core.Enums.State.Completed, JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: false, ExplainedOverlapAllowed: false),
            stuck,
            null,
            Landing.ByConstruction("no fault: a measurement of how two processes share load"));
    }

    // How much of [from, to] the given process had a worker with no handler running.
    private static TimeSpan FreeTime(IReadOnlyList<HandlerAttempt> attempts, int pid, DateTime from, DateTime to)
    {
        var there = attempts
            .Where(x => x.ProcessId == pid)
            .ToList();
        var free = TimeSpan.Zero;
        for (var at = from; at < to; at += Step)
        {
            var moment = at;
            var running = there.Count(x => x.StartedAt <= moment && (x.FinishedAt ?? DateTime.MaxValue) > moment);
            if (running < PrefetchMeasures.Workers)
            {
                free += Step;
            }
        }

        return free;
    }

    // The first moment each job was seen Processing, and on which server. A job claimed and started between two
    // samples is seen first already running; its wait then reads as at most one sample interval too short.
    private static async Task SampleAsync(Trial trial, Dictionary<Guid, (DateTime At, string Server)> claims, CancellationToken cancellationToken)
    {
        var owners = await trial.OwnersAsync();
        using var timer = new PeriodicTimer(SampleInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                // Stamped once the rows are read: a job claimed while the query ran must not look claimed earlier.
                var processing = await trial.ProcessingAsync();
                var seenAt = DateTime.UtcNow;
                foreach (var (id, owner) in processing)
                {
                    if (owner is not { } ownerId || claims.ContainsKey(id))
                    {
                        continue;
                    }

                    if (!owners.ContainsKey(ownerId))
                    {
                        owners = await trial.OwnersAsync();
                    }

                    if (owners.TryGetValue(ownerId, out var server))
                    {
                        claims[id] = (seenAt, server);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Sampling ends when the trial has quiesced.
        }
    }
}
