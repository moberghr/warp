using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Fixtures;

// Diagnostics for a stalled test-host stop (#447, open question 5). Off unless WARP_TEST_STALL_WATCHDOG_MS is set; then
// every WarpTestServer stop is watched, and a stop that outlasts the threshold writes one file to WARP_TEST_STALL_DIR
// (default: the temp directory) with what this process was doing at that moment:
// - every stop in flight (do hosts on different files stall together?),
// - the thread pool (threads, queued work items) and a history of how late a work item queued every 25 ms started:
//   a starved pool shows as a growing delay, a pool that runs shows as near zero,
// - GC pause totals and the last GC's pause,
// - every SQLite write gate (holder, how long held, waiters, held keys) and, on net10.0, every pool-open lock,
// - the managed stacks of every thread, from dotnet-stack (WARP_TEST_DOTNET_STACK, the tool's path).
// The watchdog runs on a dedicated thread, so a starved pool cannot delay it.
internal static class StallWatchdog
{
    private const int HistoryLength = 800;
    private const int TickMilliseconds = 25;

    private static readonly int? ThresholdMs = int.TryParse(
        Environment.GetEnvironmentVariable("WARP_TEST_STALL_WATCHDOG_MS"),
        NumberStyles.Integer,
        CultureInfo.InvariantCulture,
        out var x) ? x : null;

    private static readonly ConcurrentDictionary<long, Watched> InFlight = new();
    private static readonly (long At, double DelayMs, long Queued, int Threads)[] History = new (long, double, long, int)[HistoryLength];
    private static readonly Lock HistoryLock = new();
    private static long _nextId;
    private static int _historyNext;
    private static Thread? _thread;

    public static bool Enabled => ThresholdMs is not null;

    public static IDisposable Watch(string what) => Watch(what, null);

    // describe: what the watched operation is waiting on, read when it stalls (AsyncTaskTree).
    public static IDisposable Watch(string what, Func<string>? describe)
    {
        if (ThresholdMs is null)
        {
            return NoWatch.Instance;
        }

        EnsureStarted();
        var id = Interlocked.Increment(ref _nextId);
        InFlight[id] = new Watched(what, Stopwatch.GetTimestamp(), describe);

        return new Release(id);
    }

    private static void EnsureStarted()
    {
        if (Volatile.Read(ref _thread) is not null)
        {
            return;
        }

        // The runtime's async-debugging list of active tasks (what a debugger's Tasks window reads): an async method
        // started through Task.Run (.NET 10's BackgroundService) is referenced only from it.
        typeof(Task).GetField("s_asyncDebuggingEnabled", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, true);

        var thread = new Thread(Run) { IsBackground = true, Name = "warp-stall-watchdog" };
        if (Interlocked.CompareExchange(ref _thread, thread, null) is null)
        {
            thread.Start();
        }
    }

    private static void Run()
    {
        long probeQueuedAt = 0;

        // For the life of the test process (a background thread).
        while (!Environment.HasShutdownStarted)
        {
            Thread.Sleep(TickMilliseconds);

            // One probe in flight at a time: queued now, it records how long the pool took to start it.
            if (Interlocked.CompareExchange(ref probeQueuedAt, Stopwatch.GetTimestamp(), 0) == 0)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    _ =>
                    {
                        var queuedAt = Interlocked.Exchange(ref probeQueuedAt, 0);
                        Record(Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
                    },
                    null);
            }
            else
            {
                // Still not started: record the delay so far, so a starved pool shows while it is starved.
                Record(Stopwatch.GetElapsedTime(Volatile.Read(ref probeQueuedAt)).TotalMilliseconds);
            }

            foreach (var (id, watched) in InFlight)
            {
                if (!watched.Dumped && Stopwatch.GetElapsedTime(watched.StartedAt).TotalMilliseconds > ThresholdMs)
                {
                    InFlight[id] = watched with { Dumped = true };
                    Dump(watched);
                }
            }
        }
    }

    private static void Record(double delayMs)
    {
        lock (HistoryLock)
        {
            History[_historyNext % HistoryLength] = (Stopwatch.GetTimestamp(), delayMs, ThreadPool.PendingWorkItemCount, ThreadPool.ThreadCount);
            _historyNext++;
        }
    }

#pragma warning disable CA1031 // diagnostics must never throw into the test process
    private static void Dump(Watched watched)
    {
        var now = Stopwatch.GetTimestamp();
        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"STALL {DateTime.UtcNow:O} pid={Environment.ProcessId}: '{watched.What}' running for {Stopwatch.GetElapsedTime(watched.StartedAt, now).TotalMilliseconds:0} ms (threshold {ThresholdMs} ms)");
        report.AppendLine("-- in flight");
        foreach (var other in InFlight.Values.OrderBy(x => x.StartedAt))
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"   {Stopwatch.GetElapsedTime(other.StartedAt, now).TotalMilliseconds,8:0} ms  {other.What}");
        }

        report.AppendLine(CultureInfo.InvariantCulture, $"-- thread pool: threads={ThreadPool.ThreadCount} queued={ThreadPool.PendingWorkItemCount} completed={ThreadPool.CompletedWorkItemCount} process threads={Process.GetCurrentProcess().Threads.Count}");
        var gc = GC.GetGCMemoryInfo(GCKind.Any);
        report.AppendLine(CultureInfo.InvariantCulture, $"-- gc: total pause={GC.GetTotalPauseDuration().TotalMilliseconds:0} ms gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)} last pause={(gc.PauseDurations.Length > 0 ? gc.PauseDurations[0].TotalMilliseconds : 0):0.0} ms heap={gc.HeapSizeBytes / 1048576} MB");
        report.AppendLine("-- pool start delay, last 10 s (ms ago: delay ms, queued, threads), worst first then in time order");
        lock (HistoryLock)
        {
            var samples = History
                .Where(x => x.At != 0)
                .Where(x => Stopwatch.GetElapsedTime(x.At, now).TotalSeconds <= 10)
                .OrderBy(x => x.At)
                .ToList();
            foreach (var sample in samples.OrderByDescending(x => x.DelayMs).Take(10))
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"   worst {Stopwatch.GetElapsedTime(sample.At, now).TotalMilliseconds,6:0}: {sample.DelayMs,8:0.0} {sample.Queued,5} {sample.Threads,4}");
            }

            foreach (var sample in samples.Where((_, i) => i % 8 == 0))
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"   {Stopwatch.GetElapsedTime(sample.At, now).TotalMilliseconds,6:0}: {sample.DelayMs,8:0.0} {sample.Queued,5} {sample.Threads,4}");
            }
        }

        if (watched.Describe is { } describe)
        {
            report.AppendLine("-- what it waits for (async task tree)");
            try
            {
                report.AppendLine(describe());
            }
            catch (Exception ex)
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"   unreadable: {ex.GetType().Name}: {ex.Message}");
            }
        }

        report.AppendLine("-- pending Warp async methods (runtime's active-task list)");
        try
        {
            report.AppendLine(AsyncTaskTree.DescribeActiveWarpMethods());
        }
        catch (Exception ex)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"   unreadable: {ex.GetType().Name}: {ex.Message}");
        }

        report.AppendLine("-- write gates");
        try
        {
            AppendGates(report);
        }
        catch (Exception ex)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"   unreadable: {ex.GetType().Name}: {ex.Message}");
        }

        var directory = Environment.GetEnvironmentVariable("WARP_TEST_STALL_DIR") ?? Path.GetTempPath();
        var file = Path.Combine(directory, $"stall-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}.txt");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(file, report.ToString());
            Console.Error.WriteLine($"[WARP-STALL] {file}");
            AppendStacks(file);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARP-STALL] could not write {file}: {ex.Message}");
        }
    }

    private static void AppendGates(StringBuilder report)
    {
        const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
        var gates = (ConcurrentDictionary<string, SqliteWriteGate>)typeof(SqliteWriteGate).GetField("GatesByFile", Static)!.GetValue(null)!;
        foreach (var (file, gate) in gates)
        {
            var semaphore = (SemaphoreSlim)typeof(SqliteWriteGate).GetField("_semaphore", Instance)!.GetValue(gate)!;
            var waiters = typeof(SemaphoreSlim).GetField("m_waitCount", Instance)?.GetValue(semaphore);
            var asyncWaiters = CountAsyncWaiters(semaphore);
            var heldSince = (long)typeof(SqliteWriteGate).GetField("_heldSince", Instance)!.GetValue(gate)!;
            var keys = (ConcurrentDictionary<string, byte>)typeof(SqliteWriteGate).GetField("_heldKeys", Instance)!.GetValue(gate)!;
            var holder = gate.Holder;
            report.AppendLine(CultureInfo.InvariantCulture, $"   {Path.GetFileName(Path.GetDirectoryName(file))}/{Path.GetFileName(file)}: free={semaphore.CurrentCount} holder={(holder is null ? "none" : holder.GetHashCode().ToString(CultureInfo.InvariantCulture))} held for={(holder is null ? 0 : Stopwatch.GetElapsedTime(heldSince).TotalMilliseconds):0} ms sync waiters={waiters} async waiters={asyncWaiters} keys=[{string.Join(",", keys.Keys)}]");
        }

#if !NET11_0_OR_GREATER
        var locks = (ConcurrentDictionary<string, SemaphoreSlim?>)typeof(SqlitePoolOpenInterceptor).GetField("Locks", Static)!.GetValue(null)!;
        foreach (var (connectionString, pool) in locks)
        {
            if (pool is not null && pool.CurrentCount == 0)
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"   pool-open lock TAKEN: {connectionString}");
            }
        }
#endif
    }

    // SemaphoreSlim keeps its async waiters in a linked list (m_asyncHead, Next).
    private static int CountAsyncWaiters(SemaphoreSlim semaphore)
    {
        const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
        var node = typeof(SemaphoreSlim).GetField("m_asyncHead", Instance)?.GetValue(semaphore);
        var count = 0;
        while (node is not null && count < 10_000)
        {
            count++;
            node = node.GetType().GetField("Next", Instance)?.GetValue(node);
        }

        return count;
    }

    private static int _dumped;

    // dotnet-dump (WARP_TEST_DOTNET_DUMP, the tool's path) writes one full dump, on the first stall only: the pending
    // async state machines (SOS dumpasync) show an await that never completes, which no thread's stack does.
    private static void CollectDump(string file)
    {
        var tool = Environment.GetEnvironmentVariable("WARP_TEST_DOTNET_DUMP");
        if (string.IsNullOrEmpty(tool) || Interlocked.Exchange(ref _dumped, 1) == 1)
        {
            return;
        }

        var start = new ProcessStartInfo(tool, ["collect", "-p", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), "--type", "Full", "-o", file + ".dmp"])
        {
            UseShellExecute = false,
        };
        Process.Start(start);
    }

    // dotnet-stack attaches through the diagnostics port and reads every managed thread's stack. Not awaited.
    private static void AppendStacks(string file)
    {
        CollectDump(file);
        var tool = Environment.GetEnvironmentVariable("WARP_TEST_DOTNET_STACK");
        if (string.IsNullOrEmpty(tool))
        {
            return;
        }

        var start = new ProcessStartInfo(tool, ["report", "-p", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        var process = Process.Start(start)!;
        _ = Task.Run(async () =>
        {
            var stacks = await process.StandardOutput.ReadToEndAsync();
            var errors = await process.StandardError.ReadToEndAsync();
            await File.AppendAllTextAsync(file, "-- managed stacks (dotnet-stack)\n" + stacks + errors);
        });
    }
#pragma warning restore CA1031

    private sealed record Watched(string What, long StartedAt, Func<string>? Describe, bool Dumped = false);

    private sealed class Release(long id) : IDisposable
    {
        public void Dispose() => InFlight.TryRemove(id, out _);
    }

    private sealed class NoWatch : IDisposable
    {
        public static readonly NoWatch Instance = new();

        public void Dispose()
        {
        }
    }
}
