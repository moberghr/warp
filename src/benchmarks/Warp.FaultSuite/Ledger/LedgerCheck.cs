using Microsoft.EntityFrameworkCore;
using Warp.Core.Enums;

namespace Warp.FaultSuite.Ledger;

/// <summary>
/// Decides a trial from the final database state and the effect store. Pure: no database, no clock.
/// <para>
/// Hard invariants, any of which fails the trial:
/// L1 every accepted job has exactly one row, and no job row exists that nobody accepted;
/// L2 the job ended in its expected state;
/// L3 exactly one terminal log row (Completed, Failed or Deleted), naming that state;
/// L4 the row is clean: no run id, worker, keep-alive or pending cancellation left behind;
/// L5 handler attempts never exceed one plus one per recovery requeue (a hand-back or a Wait-mode reschedule ends its
/// claim before the handler starts, so it allows no other attempt);
/// L6 a completed job has a finished attempt, and an attempt left unfinished was on a process that died;
/// L7 two attempts of one job never ran at once, unless the trial allows it and a recovery row written before the
/// later attempt started explains it;
/// L8 "Processing" log rows never exceed claims (one, plus one per recovery requeue, hand-back or Wait-mode
/// reschedule);
/// L9 recovery requeues appear only on jobs the fault could reach, in trials that expect recovery; hand-backs
/// likewise, unless the trial allows them everywhere; no cancellation rows appear at all;
/// L10 a job the fault could not reach ran exactly once, with one "Processing" row (one more per hand-back where the
/// trial allows them), and a job with an exact requeue or attempt count has exactly that many;
/// L13 the recovery stat keys equal the recovery log rows, which recovery writes in the same transaction (the total also
/// counts a Wait-mode limit's requeue rows where the trial allows them);
/// L14 outcome stats never count more jobs than ended that way;
/// L15 the control trial is perfect, its success count included.
/// </para>
/// </summary>
public static class LedgerCheck
{
    /// <summary>Reads the ledger from <paramref name="context"/> (see <see cref="LedgerReader"/>) and evaluates it.</summary>
    public static async Task<LedgerResult> CheckAsync(DbContext context, LedgerInput input, CancellationToken cancellationToken = default)
    {
        var snapshot = await LedgerReader.ReadAsync(context, cancellationToken);

        return Evaluate(snapshot, input);
    }

    public static LedgerResult Evaluate(LedgerSnapshot snapshot, LedgerInput input)
    {
        var violations = new List<LedgerViolation>();
        var rowsById = snapshot.Jobs
            .GroupBy(x => x.Id)
            .ToDictionary(x => x.Key, x => x.ToList());
        var logsByJob = snapshot.Logs
            .GroupBy(x => x.JobId)
            .ToDictionary(x => x.Key, x => x.ToList());
        var attemptsByJob = input.Attempts
            .GroupBy(x => x.JobId)
            .ToDictionary(x => x.Key, x => x.OrderBy(y => y.StartedAt).ToList());
        var deaths = input.Deaths
            .GroupBy(x => x.ProcessId)
            .ToDictionary(x => x.Key, x => x.Min(y => y.DiedAt));
        var expectedIds = input.Jobs
            .Select(x => x.Id)
            .ToHashSet();

        foreach (var phantom in rowsById.Keys.Where(x => !expectedIds.Contains(x)))
        {
            violations.Add(new LedgerViolation("L1", phantom, "a job row exists that no committed enqueue produced"));
        }

        var reruns = 0;
        var jobsRerun = 0;
        var overlaps = 0;
        foreach (var expected in input.Jobs)
        {
            var logs = logsByJob.GetValueOrDefault(expected.Id) ?? [];
            var attempts = attemptsByJob.GetValueOrDefault(expected.Id) ?? [];
            if (attempts.Count > 1)
            {
                reruns += attempts.Count - 1;
                jobsRerun++;
            }

            overlaps += CheckJob(expected, rowsById.GetValueOrDefault(expected.Id), logs, attempts, deaths, input.Rules, violations);
        }

        var recoveryRequeues = snapshot.Logs.Count(IsRecoveryRequeue);
        var completed = snapshot.Jobs.Count(x => x.State == State.Completed);
        var failed = snapshot.Jobs.Count(x => x.State == State.Failed);
        var succeeded = snapshot.Stats.GetValueOrDefault(LedgerStatKeys.Succeeded);

        CheckStats(snapshot, input, recoveryRequeues, completed, failed, succeeded, violations);

        var numbers = new LedgerNumbers(
            input.Jobs.Count,
            completed,
            reruns,
            jobsRerun,
            recoveryRequeues,
            snapshot.Logs.Count(IsHandBack),
            overlaps,
            succeeded,
            completed - succeeded);

        return new LedgerResult(violations, numbers);
    }

    // Returns the job's explained overlaps (two attempts at once, a recovery row inside the earlier one).
    private static int CheckJob(
        ExpectedJob expected,
        List<JobRow>? rows,
        List<LogRow> logs,
        List<HandlerAttempt> attempts,
        Dictionary<int, DateTime> deaths,
        TrialRules rules,
        List<LedgerViolation> violations)
    {
        var id = expected.Id;
        if (rows is not { Count: 1 })
        {
            violations.Add(new LedgerViolation("L1", id, $"{rows?.Count ?? 0} job rows, expected exactly one"));

            return 0;
        }

        var row = rows[0];
        if (row.State != expected.ExpectedState)
        {
            violations.Add(new LedgerViolation("L2", id, $"ended {row.State}, expected {expected.ExpectedState}"));
        }

        var terminal = logs
            .Where(x => LedgerEventTypes.IsTerminal(x.EventType))
            .ToList();
        if (terminal.Count != 1)
        {
            violations.Add(new LedgerViolation("L3", id, $"{terminal.Count} terminal log rows, expected exactly one"));
        }
        else if (!string.Equals(terminal[0].EventType, row.State.ToString(), StringComparison.Ordinal))
        {
            violations.Add(new LedgerViolation("L3", id, $"terminal log row says {terminal[0].EventType}, the row says {row.State}"));
        }

        if (row.RunId is not null || row.CurrentWorkerId is not null || row.LastKeepAlive is not null || row.CancellationMode != CancellationMode.None)
        {
            var detail = $"row not clean: run id {row.RunId?.ToString() ?? "-"}, worker {row.CurrentWorkerId?.ToString() ?? "-"}, "
                + $"keep-alive {row.LastKeepAlive?.ToString("O") ?? "-"}, cancellation {row.CancellationMode}";
            violations.Add(new LedgerViolation("L4", id, detail));
        }

        var requeues = logs.Count(IsRecoveryRequeue);
        var handBacks = logs.Count(IsHandBack);

        // A hand-back and a worker-written Scheduled row (a Wait-mode limit) each end a claim without ending the job, so
        // each allows one more claim; both come before the handler starts, so neither allows another handler attempt.
        var claims = 1 + requeues + handBacks + logs.Count(IsReschedule);
        var runs = 1 + requeues;
        if (attempts.Count > runs)
        {
            violations.Add(new LedgerViolation("L5", id, $"{attempts.Count} handler attempts but only {runs} claims that could run the handler"));
        }

        var overlaps = CheckAttempts(id, row, logs, attempts, deaths, rules, violations);

        var processing = logs.Count(x => string.Equals(x.EventType, LedgerEventTypes.Processing, StringComparison.Ordinal));
        if (processing > claims)
        {
            violations.Add(new LedgerViolation("L8", id, $"{processing} Processing log rows but only {claims} claims"));
        }

        CheckExposure(expected, logs, attempts, requeues, handBacks, processing, rules, violations);

        return overlaps;
    }

    private static int CheckAttempts(
        Guid id,
        JobRow row,
        List<LogRow> logs,
        List<HandlerAttempt> attempts,
        Dictionary<int, DateTime> deaths,
        TrialRules rules,
        List<LedgerViolation> violations)
    {
        if (row.State == State.Completed && !attempts.Any(x => x.FinishedAt is not null))
        {
            violations.Add(new LedgerViolation("L6", id, "completed, but no handler attempt finished"));
        }

        foreach (var attempt in attempts.Where(x => x.FinishedAt is null && !deaths.ContainsKey(x.ProcessId)))
        {
            violations.Add(new LedgerViolation("L6", id, $"attempt {attempt.AttemptId} on pid {attempt.ProcessId} never finished, and that process did not die"));
        }

        var overlaps = 0;

        // Attempts are ordered by start, and each is compared with every earlier one, so a stale attempt that ran on
        // past several later ones counts once against each. An attempt ends when it finished, or when its process
        // died; one that has neither already failed L6 and is treated as never ending.
        foreach (var (earlier, later) in attempts.SelectMany((x, i) => attempts.Skip(i + 1).Select(y => (x, y))))
        {
            var end = earlier.FinishedAt
                ?? (deaths.TryGetValue(earlier.ProcessId, out var died) ? died : DateTime.MaxValue);
            if (later.StartedAt >= end)
            {
                continue;
            }

            // Only a recovery row that came before the later attempt started could have made its claim possible.
            var explained = logs
                .Where(IsRecoveryRequeue)
                .Any(x => x.Timestamp >= earlier.StartedAt && x.Timestamp <= later.StartedAt);
            if (rules.ExplainedOverlapAllowed && explained)
            {
                overlaps++;

                continue;
            }

            var detail = $"attempt {later.AttemptId} (pid {later.ProcessId}) started while attempt {earlier.AttemptId} (pid {earlier.ProcessId}) still ran"
                + (explained ? "; a recovery row explains it, but this trial allows no overlap" : "; no recovery row explains it");
            violations.Add(new LedgerViolation("L7", id, detail));
        }

        return overlaps;
    }

    private static void CheckExposure(
        ExpectedJob expected,
        List<LogRow> logs,
        List<HandlerAttempt> attempts,
        int requeues,
        int handBacks,
        int processing,
        TrialRules rules,
        List<LedgerViolation> violations)
    {
        var id = expected.Id;
        var reachable = expected.Exposure == JobExposure.Faulted && rules.RecoveryExpected;
        if (requeues > 0 && !reachable)
        {
            violations.Add(new LedgerViolation("L9", id, $"{requeues} recovery requeues on a job the fault could not reach"));
        }

        if (handBacks > 0 && !reachable && !rules.HandBacksAllowed)
        {
            violations.Add(new LedgerViolation("L9", id, $"{handBacks} hand-backs on a job the fault could not reach"));
        }

        var cancellations = logs.Count(x =>
            string.Equals(x.EventType, LedgerEventTypes.Cancelled, StringComparison.Ordinal)
            || string.Equals(x.EventType, LedgerEventTypes.CancellationRequested, StringComparison.Ordinal));
        if (cancellations > 0)
        {
            violations.Add(new LedgerViolation("L9", id, $"{cancellations} cancellation log rows, but nothing cancelled it"));
        }

        // A worker that had already received a job writes its Processing row with the hand-back, so a trial that allows
        // hand-backs allows one more such row per hand-back; the handler still runs exactly once.
        var processingAllowed = 1 + (rules.HandBacksAllowed ? handBacks : 0);
        if (expected.Exposure == JobExposure.Untouched && (attempts.Count != 1 || processing > processingAllowed))
        {
            violations.Add(new LedgerViolation("L10", id, $"the fault could not reach it, yet it has {attempts.Count} attempts and {processing} Processing rows (expected 1 and at most {processingAllowed})"));
        }

        if (expected.ExactRequeues is { } exact && requeues != exact)
        {
            violations.Add(new LedgerViolation("L10", id, $"{requeues} recovery requeues, expected exactly {exact}"));
        }

        if (expected.ExactAttempts is { } exactAttempts && attempts.Count != exactAttempts)
        {
            violations.Add(new LedgerViolation("L10", id, $"{attempts.Count} handler attempts, expected exactly {exactAttempts}"));
        }
    }

    private static void CheckStats(
        LedgerSnapshot snapshot,
        LedgerInput input,
        int recoveryRequeues,
        int completed,
        int failed,
        long succeeded,
        List<LedgerViolation> violations)
    {
        var requeuedTotal = snapshot.Stats.GetValueOrDefault(LedgerStatKeys.Requeued);
        var requeuedRecovery = snapshot.Stats.GetValueOrDefault(LedgerStatKeys.RequeuedRecovery);

        // A stopping worker's hand-back counts nothing; a Wait-mode limit's requeue counts one.
        var policyRequeues = input.Rules.PolicyRequeuesAllowed ? snapshot.Logs.Count(x => (IsHandBack(x) && !x.StopHandBack) || IsReschedule(x)) : 0;
        if (requeuedTotal != recoveryRequeues + policyRequeues)
        {
            var policy = input.Rules.PolicyRequeuesAllowed ? $" and {policyRequeues} policy requeue rows" : string.Empty;
            violations.Add(new LedgerViolation("L13", null, $"{LedgerStatKeys.Requeued} = {requeuedTotal}, but {recoveryRequeues} recovery requeue rows{policy}"));
        }

        if (requeuedRecovery != recoveryRequeues)
        {
            violations.Add(new LedgerViolation("L13", null, $"{LedgerStatKeys.RequeuedRecovery} = {requeuedRecovery}, but {recoveryRequeues} recovery requeue rows"));
        }

        if (succeeded > completed)
        {
            violations.Add(new LedgerViolation("L14", null, $"{LedgerStatKeys.Succeeded} = {succeeded}, more than the {completed} completed jobs"));
        }

        var failedStat = snapshot.Stats.GetValueOrDefault(LedgerStatKeys.Failed);
        if (failedStat > failed)
        {
            violations.Add(new LedgerViolation("L14", null, $"{LedgerStatKeys.Failed} = {failedStat}, more than the {failed} failed jobs"));
        }

        if (!input.Rules.Control)
        {
            return;
        }

        if (input.Jobs.Any(x => x.Exposure != JobExposure.Untouched))
        {
            violations.Add(new LedgerViolation("L15", null, "a control trial must expose no job to a fault"));
        }

        var stray = snapshot.Logs.Count(x =>
            string.Equals(x.EventType, LedgerEventTypes.Requeued, StringComparison.Ordinal)
            || string.Equals(x.EventType, LedgerEventTypes.Failed, StringComparison.Ordinal)
            || string.Equals(x.EventType, LedgerEventTypes.Deleted, StringComparison.Ordinal));
        if (stray > 0)
        {
            violations.Add(new LedgerViolation("L15", null, $"{stray} Requeued, Failed or Deleted log rows in the control trial"));
        }

        if (succeeded != input.Jobs.Count)
        {
            violations.Add(new LedgerViolation("L15", null, $"{LedgerStatKeys.Succeeded} = {succeeded}, expected {input.Jobs.Count} in the control trial"));
        }
    }

    // Recovery writes its requeue row with no worker; a requeue written by a worker (a retry, a policy) has one.
    private static bool IsRecoveryRequeue(LogRow log) =>
        string.Equals(log.EventType, LedgerEventTypes.Requeued, StringComparison.Ordinal) && log.WorkerId is null;

    // A job a Wait-mode limit put back for later: "Scheduled", written by the worker that claimed it.
    private static bool IsReschedule(LogRow log) =>
        string.Equals(log.EventType, LedgerEventTypes.Scheduled, StringComparison.Ordinal) && log.WorkerId is not null;

    // A job handed back by a stopping worker before its handler started, or put back by a Wait-mode concurrency limit:
    // "Enqueued", written by that worker.
    private static bool IsHandBack(LogRow log) =>
        string.Equals(log.EventType, LedgerEventTypes.Enqueued, StringComparison.Ordinal) && log.WorkerId is not null;
}
