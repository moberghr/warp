using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// What the prefetch scenarios share: the order and the number of processes, the load stream, and how they sort
/// the jobs one process held when it went away. Every time here is on this machine's clock, the one the handlers
/// record their attempts with, so a time from the controller and an attempt's time compare directly.
/// </summary>
public static class PrefetchMeasures
{
    public const int Workers = 4;

    /// <summary>The prefetch depths compared: the shipped default (none) and eight.</summary>
    public static readonly IReadOnlyList<int> Depths = [0, 8];

    public static readonly TimeSpan StreamTick = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The jobs a process held when it went away, sorted by what its handlers had done with them: running (started,
    /// not finished), finished (its handler returned, the row still Processing: the completion was not written),
    /// or never started there (waiting in the process to start).
    /// </summary>
    public static HeldJobs Sort(IReadOnlyCollection<Guid> held, IReadOnlyList<HandlerAttempt> attempts, int pid)
    {
        var here = attempts
            .Where(x => x.ProcessId == pid)
            .Where(x => held.Contains(x.JobId))
            .ToLookup(x => x.JobId);

        var running = held.Where(x => here[x].Any(y => y.FinishedAt is null)).ToList();
        var finished = held.Where(x => here[x].Any() && here[x].All(y => y.FinishedAt is not null)).ToList();
        var waiting = held.Where(x => !here[x].Any()).ToList();

        return new HeldJobs(running, finished, waiting);
    }

    /// <summary>
    /// The same sort as of one instant, for a process that went on running after it: from the final attempt record,
    /// an attempt counts only if it had started by <paramref name="at"/>, and as running only if it had not finished
    /// by then.
    /// </summary>
    public static HeldJobs SortAt(IReadOnlyCollection<Guid> held, IReadOnlyList<HandlerAttempt> attempts, int pid, DateTime at)
    {
        var before = attempts
            .Where(x => x.ProcessId == pid)
            .Where(x => x.StartedAt < at)
            .Where(x => held.Contains(x.JobId))
            .ToLookup(x => x.JobId);

        var running = held.Where(x => before[x].Any(y => y.FinishedAt is not { } finished || finished > at)).ToList();
        var finished = held.Where(x => before[x].Any() && before[x].All(y => y.FinishedAt is { } end && end <= at)).ToList();
        var waiting = held.Where(x => !before[x].Any()).ToList();

        return new HeldJobs(running, finished, waiting);
    }

    /// <summary>For each job, how long after <paramref name="since"/> its first attempt on another process started.</summary>
    public static IReadOnlyList<TimeSpan> StartedElsewhere(
        IEnumerable<Guid> jobs,
        IReadOnlyList<HandlerAttempt> attempts,
        int pid,
        DateTime since) =>
    [
        .. jobs
            .Select(x => attempts
                .Where(y => y.JobId == x)
                .Where(y => y.ProcessId != pid)
                .Min(y => (DateTime?)y.StartedAt))
            .Where(x => x is not null)
            .Select(x => x!.Value - since),
    ];

    public static TimeSpan? Median(IReadOnlyList<TimeSpan> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        var sorted = values.Order().ToList();
        var middle = sorted.Count / 2;

        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    public static TimeSpan? Max(IReadOnlyList<TimeSpan> values) => values.Count == 0 ? null : values.Max();
}

/// <summary>The jobs a process held when it went away, by what its handlers had done with them.</summary>
public sealed record HeldJobs(IReadOnlyList<Guid> Running, IReadOnlyList<Guid> Finished, IReadOnlyList<Guid> Waiting)
{
    public IEnumerable<Guid> All => Running.Concat(Finished).Concat(Waiting);
}
