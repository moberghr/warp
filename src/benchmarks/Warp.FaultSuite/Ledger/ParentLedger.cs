using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;
using Warp.Core.Enums;

namespace Warp.FaultSuite.Ledger;

/// <summary>
/// A parent the system accepted (a message or a batch, or a batch continuation), how it must end, and the children
/// it must have: <paramref name="JobChildren"/> jobs (one per handler for a message, one per item for a batch) and
/// <paramref name="BatchChildren"/> continuation batches. For a message, <paramref name="Handlers"/> names the handler
/// types (full names) its children must be, one each.
/// </summary>
public sealed record ExpectedParent(Guid Id, JobKind Kind, State ExpectedState, int JobChildren, int BatchChildren = 0, IReadOnlySet<string>? Handlers = null);

/// <summary>One row of a parent tree: a parent, or one of its descendants.</summary>
public sealed record TreeRow(
    Guid Id,
    Guid? ParentJobId,
    JobKind Kind,
    State State,
    string? HandlerType,
    ContinuationOptions? ContinuationOptions,
    Guid? RunId,
    Guid? CurrentWorkerId,
    CancellationMode CancellationMode,
    DateTime? ExpireAt);

/// <summary>
/// The parent half of the ledger: L11 and L12. Pure, like <see cref="LedgerCheck"/>; it reads every job row's place
/// in its tree and the parents' log rows, and leaves the children to <see cref="LedgerCheck"/>, which holds each
/// child to the job rules.
/// <para>
/// L11 a parent ended once, in its expected state, consistent with its children and its continuation options: it is
/// terminal only when every child job is, completed only when its children allow it, its row is clean, it has at most
/// one terminal log row (the Orchestrator writes none today; a row that is there must name the state), and a
/// continuation under it was released exactly when the parent's outcome releases it.
/// L12 a parent has exactly its children: one job per handler for a message (no handler twice) and one "Routed" row,
/// the item count for a batch, and the continuation batches it was given.
/// </para>
/// </summary>
public static class ParentLedger
{
    public const string Routed = "Routed";

    /// <summary>Every job row's place in its tree, through EF and Warp's public entity type only.</summary>
    public static Task<List<TreeRow>> ReadTreeAsync(DbContext context, CancellationToken cancellationToken = default) =>
        context.Set<Job>()
            .AsNoTracking()
            .Select(x =>
                new TreeRow(x.Id, x.ParentJobId, x.Kind, x.CurrentState, x.HandlerType, x.ContinuationOptions, x.RunId, x.CurrentWorkerId, x.CancellationMode, x.ExpireAt))
            .ToListAsync(cancellationToken);

    /// <summary>Every row under the given parents, at any depth (a continuation batch's items included).</summary>
    public static List<TreeRow> Descendants(IReadOnlyList<TreeRow> rows, IEnumerable<Guid> parents)
    {
        var byParent = rows
            .Where(x => x.ParentJobId is not null)
            .ToLookup(x => x.ParentJobId!.Value);
        var found = new List<TreeRow>();
        var seen = new HashSet<Guid>();
        var next = new Queue<Guid>(parents);
        while (next.TryDequeue(out var id))
        {
            foreach (var child in byParent[id].Where(x => seen.Add(x.Id)))
            {
                found.Add(child);
                next.Enqueue(child.Id);
            }
        }

        return found;
    }

    public static IReadOnlyList<LedgerViolation> Evaluate(IReadOnlyList<ExpectedParent> parents, IReadOnlyList<TreeRow> rows, IReadOnlyList<LogRow> logs)
    {
        var violations = new List<LedgerViolation>();
        var rowsById = rows
            .GroupBy(x => x.Id)
            .ToDictionary(x => x.Key, x => x.ToList());
        var children = rows
            .Where(x => x.ParentJobId is not null)
            .ToLookup(x => x.ParentJobId!.Value);
        var logsByJob = logs.ToLookup(x => x.JobId);
        foreach (var expected in parents)
        {
            if (!rowsById.TryGetValue(expected.Id, out var found) || found.Count != 1)
            {
                violations.Add(new LedgerViolation("L11", expected.Id, $"{found?.Count ?? 0} parent rows, expected exactly one"));

                continue;
            }

            List<TreeRow> own = [.. children[expected.Id]];
            List<LogRow> parentLogs = [.. logsByJob[expected.Id]];
            CheckOutcome(expected, found[0], own, parentLogs, violations);
            CheckChildren(expected, own, parentLogs, violations);
        }

        return violations;
    }

    private static void CheckOutcome(ExpectedParent expected, TreeRow row, List<TreeRow> children, List<LogRow> logs, List<LedgerViolation> violations)
    {
        var id = expected.Id;
        if (row.State != expected.ExpectedState)
        {
            violations.Add(new LedgerViolation("L11", id, $"parent ended {row.State}, expected {expected.ExpectedState}"));
        }

        if (row.RunId is not null || row.CurrentWorkerId is not null || row.CancellationMode != CancellationMode.None)
        {
            violations.Add(new LedgerViolation("L11", id, $"parent row not clean: run id {row.RunId?.ToString() ?? "-"}, worker {row.CurrentWorkerId?.ToString() ?? "-"}, cancellation {row.CancellationMode}"));
        }

        var terminal = logs
            .Where(x => LedgerEventTypes.IsTerminal(x.EventType))
            .ToList();
        if (terminal.Count > 1)
        {
            violations.Add(new LedgerViolation("L11", id, $"{terminal.Count} terminal log rows on the parent, at most one allowed"));
        }
        else if (terminal.Count == 1 && !string.Equals(terminal[0].EventType, row.State.ToString(), StringComparison.Ordinal))
        {
            violations.Add(new LedgerViolation("L11", id, $"the parent's terminal log row says {terminal[0].EventType}, the row says {row.State}"));
        }

        var jobs = children
            .Where(x => x.Kind == JobKind.Job)
            .ToList();
        var open = jobs.Count(x => !IsTerminal(x.State));
        if (IsTerminal(row.State) && open > 0)
        {
            violations.Add(new LedgerViolation("L11", id, $"the parent ended {row.State} while {open} of its jobs had not"));
        }

        var anyFinished = row.ContinuationOptions == ContinuationOptions.OnAnyFinishedState;
        var failed = jobs.Count(x => x.State == State.Failed);
        if (row.State == State.Completed && failed > 0 && !anyFinished)
        {
            violations.Add(new LedgerViolation("L11", id, $"the parent completed although {failed} of its jobs failed"));
        }

        if (row.State == State.Completed && !anyFinished && expected.Kind == JobKind.Batch && jobs.Any(x => x.State != State.Completed))
        {
            violations.Add(new LedgerViolation("L11", id, "the batch completed although not every item completed"));
        }

        // A continuation waits in Awaiting until its parent's outcome releases it, and is released at most once: it is
        // never Awaiting under a parent that released it, and never released under one that did not.
        var releases = row.State == State.Completed || (row.State == State.Failed && anyFinished);
        foreach (var continuation in children.Where(x => x.Kind == JobKind.Batch))
        {
            if (releases && continuation.State == State.Awaiting)
            {
                violations.Add(new LedgerViolation("L11", id, $"continuation {continuation.Id} is still Awaiting under a parent that ended {row.State}"));
            }

            if (!releases && IsTerminal(row.State) && continuation.State != State.Awaiting)
            {
                violations.Add(new LedgerViolation("L11", id, $"continuation {continuation.Id} was released ({continuation.State}) under a parent that ended {row.State}"));
            }
        }
    }

    private static void CheckChildren(ExpectedParent expected, List<TreeRow> children, List<LogRow> logs, List<LedgerViolation> violations)
    {
        var id = expected.Id;
        var jobs = children
            .Where(x => x.Kind == JobKind.Job)
            .ToList();
        if (jobs.Count != expected.JobChildren)
        {
            violations.Add(new LedgerViolation("L12", id, $"{jobs.Count} child jobs, expected exactly {expected.JobChildren}"));
        }

        var batches = children.Count(x => x.Kind == JobKind.Batch);
        if (batches != expected.BatchChildren)
        {
            violations.Add(new LedgerViolation("L12", id, $"{batches} continuation batches, expected exactly {expected.BatchChildren}"));
        }

        if (expected.Kind != JobKind.Message)
        {
            return;
        }

        foreach (var twice in jobs.GroupBy(x => x.HandlerType ?? "-", StringComparer.Ordinal).Where(x => x.Count() > 1))
        {
            violations.Add(new LedgerViolation("L12", id, $"{twice.Count()} child jobs for one handler ({ShortName(twice.Key)})"));
        }

        if (expected.Handlers is { } handlers)
        {
            var actual = jobs
                .Select(x => x.HandlerType is null ? "-" : ShortName(x.HandlerType))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var missing in handlers.Where(x => !actual.Contains(x)))
            {
                violations.Add(new LedgerViolation("L12", id, $"no child job for handler {missing}"));
            }

            foreach (var stray in actual.Where(x => !handlers.Contains(x)))
            {
                violations.Add(new LedgerViolation("L12", id, $"a child job for handler {stray}, which the message does not route to"));
            }
        }

        var routed = logs.Count(x => string.Equals(x.EventType, Routed, StringComparison.Ordinal));
        if (routed != 1)
        {
            violations.Add(new LedgerViolation("L12", id, $"{routed} Routed log rows, expected exactly one"));
        }
    }

    private static bool IsTerminal(State state) => state is State.Completed or State.Failed or State.Deleted;

    private static string ShortName(string handlerType) => handlerType.Split(',')[0];
}
