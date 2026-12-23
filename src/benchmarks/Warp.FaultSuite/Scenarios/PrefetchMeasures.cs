using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Effects;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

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
    /// Reads of a target that holds enough jobs, taken at most before the fault goes ahead without it full. Reads
    /// while it holds fewer (a process backing off after it found the queue empty) count only against the time.
    /// </summary>
    public const int FullReads = 100;

    /// <summary>How long a read that looks full waits for late attempt writes before it is confirmed.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(50);

    /// <summary>The time the reads may take, the wait the scenarios had before.</summary>
    public static readonly TimeSpan FullWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Reads what the target holds until it is full at one read: running plus never started reaches
    /// <paramref name="capacity"/>, a finished job whose completion was not written counting as a free worker. The
    /// fault goes right after that read. Bounded by <see cref="FullReads"/> reads within <see cref="FullWait"/>;
    /// a target never seen full is left to the verdict, which judges fullness again from the final record. Each read
    /// is judged as of the instant it started, as the verdict judges it.
    /// </summary>
    public static async Task<FullRead> WaitForFullAsync(Trial trial, WorkerProcess worker, int capacity)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var reads = 0;
        while (true)
        {
            // Stamped once the held set is read: a job claimed during the read is not counted as waiting before it was
            // claimed, and one that finished during it counts as finished.
            var held = await trial.HeldByAsync(worker);
            var readAt = DateTime.UtcNow;
            if (held.Count >= capacity)
            {
                reads++;
            }

            var sorted = SortAt(held, await trial.Effects.ReadAttemptsAsync(worker.Pid), worker.Pid, readAt);
            var full = sorted.Running.Count + sorted.Waiting.Count >= capacity;
            if (full)
            {
                // The handlers write their attempts to one file from several processes, so a finish stamped before
                // the read can land after it. Give those writes a moment, read once more and judge as the verdict
                // will, as of the same instant.
                await Task.Delay(Settle, trial.Stopping);
                sorted = SortAt(held, await trial.Effects.ReadAttemptsAsync(worker.Pid), worker.Pid, readAt);
                full = sorted.Running.Count + sorted.Waiting.Count >= capacity;
            }

            if (full || reads >= FullReads || watch.Elapsed > FullWait)
            {
                trial.Note(full
                    ? $"{worker.Options.Name} full at read {reads} ({watch.Elapsed.TotalSeconds:F1}s): {sorted.Running.Count} running, {sorted.Waiting.Count} not started"
                    : $"{worker.Options.Name} never seen full in {reads} reads ({watch.Elapsed.TotalSeconds:F1}s)");
                trial.Measure("reads until full", full ? reads.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-");

                return new FullRead(held, readAt);
            }

            if (held.Count < capacity)
            {
                // Not even holding enough yet: no point reading at full speed.
                await Task.Delay(StreamTick, trial.Stopping);
            }
        }
    }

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

/// <summary>The held jobs of the last read before the fault, and when that read started.</summary>
public sealed record FullRead(IReadOnlyList<Guid> Held, DateTime ReadAt);
