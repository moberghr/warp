using Warp.Core.Enums;

namespace Warp.FaultSuite.Ledger;

// The ledger's inputs and outputs. This folder is compiled into Warp.Tests as well (see its csproj), so it
// depends on EF Core and Warp's public entity types only.

/// <summary>Whether the trial's fault could have reached a job.</summary>
public enum JobExposure
{
    /// <summary>The fault could not reach it: it must run exactly once and never be requeued.</summary>
    Untouched = 1,

    /// <summary>The fault could reach it (an attempt on a killed process): recovery and a second run are allowed.</summary>
    Faulted = 2,
}

/// <summary>A job the system accepted (its enqueue committed), and how it must end.</summary>
public sealed record ExpectedJob(Guid Id, State ExpectedState, JobExposure Exposure, int? ExactRequeues = null, int? ExactAttempts = null);

/// <summary>One handler attempt, as the handler recorded it in the effect store.</summary>
public sealed record HandlerAttempt(Guid JobId, Guid AttemptId, int ProcessId, DateTime StartedAt, DateTime? FinishedAt);

/// <summary>A process the trial killed, and when it was gone.</summary>
public sealed record ProcessDeath(int ProcessId, DateTime DiedAt);

/// <summary>
/// What the trial allows. <paramref name="Control"/>: the no-fault trial, which must be perfect.
/// <paramref name="RecoveryExpected"/>: the fault leaves jobs to crash recovery. <paramref name="ExplainedOverlapAllowed"/>:
/// two attempts of one job may run at once when a recovery row explains it (a paused process, not a killed one).
/// <paramref name="HandBacksAllowed"/>: a stopping worker may hand jobs it never started back, on any job.
/// <paramref name="PolicyRequeuesAllowed"/>: a Wait-mode limit may put a job back (an Enqueued or Scheduled row written
/// by a worker), and each such row counts in <c>stats:requeued</c> beside the recovery rows.
/// </summary>
public sealed record TrialRules(bool Control, bool RecoveryExpected, bool ExplainedOverlapAllowed, bool HandBacksAllowed = false, bool PolicyRequeuesAllowed = false);

public sealed record LedgerInput(
    IReadOnlyList<ExpectedJob> Jobs,
    IReadOnlyList<HandlerAttempt> Attempts,
    IReadOnlyList<ProcessDeath> Deaths,
    TrialRules Rules);

public sealed record JobRow(
    Guid Id,
    JobKind Kind,
    State State,
    Guid? RunId,
    Guid? CurrentWorkerId,
    DateTime? LastKeepAlive,
    CancellationMode CancellationMode);

public sealed record LogRow(Guid JobId, string EventType, DateTime Timestamp, Guid? WorkerId, bool StopHandBack = false);

/// <summary>Warp's tables after quiesce, as the ledger needs them.</summary>
public sealed record LedgerSnapshot(
    IReadOnlyList<JobRow> Jobs,
    IReadOnlyList<LogRow> Logs,
    IReadOnlyDictionary<string, long> Stats);

/// <summary>One broken invariant. <see cref="Invariant"/> is its code, L1 to L15.</summary>
public sealed record LedgerViolation(string Invariant, Guid? JobId, string Detail);

/// <summary>Numbers the ledger reports and never fails on.</summary>
public sealed record LedgerNumbers(
    int Jobs,
    int Completed,
    int Reruns,
    int JobsRerun,
    int RecoveryRequeues,
    int HandBacks,
    int ExplainedOverlaps,
    long StatsSucceeded,
    long StatsDeficit);

public sealed record LedgerResult(IReadOnlyList<LedgerViolation> Violations, LedgerNumbers Numbers)
{
    public bool Passed => Violations.Count == 0;
}
