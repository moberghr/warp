using System.Diagnostics;
using System.Globalization;
using System.Runtime;

namespace Warp.Comparison;

/// <summary>
/// The process's memory over the window, sampled on a dedicated thread of its own (not the thread pool, so it neither
/// takes a pool thread from the arm nor waits behind one): the managed heap (<see cref="GC.GetTotalMemory(bool)"/>
/// without a collection, so it includes garbage not yet collected, which is what the process holds) and the process's
/// memory as the OS counts it (<see cref="ProcessMemory"/>). A sample is a point in time: a peak shorter than the
/// interval can fall between two samples. What the sampler itself allocates is counted on its thread and handed back,
/// so the window's allocation can leave it out.
/// </summary>
internal sealed class MemorySampler : IDisposable
{
    private readonly int _intervalMs;
    private readonly Thread? _thread;
    private readonly ManualResetEventSlim _stop = new();
    private long _peakHeap;
    private long _peakProcess;
    private long _samples;
    private long _ownAllocated;

    public MemorySampler(int intervalMs)
    {
        _intervalMs = intervalMs;
        if (intervalMs <= 0)
        {
            return;
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "comparison-memory-sampler", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Stops sampling and returns what it saw. Null peaks when sampling was off.</summary>
    public MemorySamples Stop()
    {
        if (_thread is null)
        {
            return new MemorySamples(0, null, null, 0, 0);
        }

        _stop.Set();
        _thread.Join();

        return new MemorySamples(_intervalMs, _peakHeap, _peakProcess, _samples, _ownAllocated);
    }

    public void Dispose()
    {
        _stop.Set();
        _thread?.Join();
        _stop.Dispose();
    }

    private void Run()
    {
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        do
        {
            _peakHeap = Math.Max(_peakHeap, GC.GetTotalMemory(forceFullCollection: false));
            _peakProcess = Math.Max(_peakProcess, ProcessMemory.Read().Bytes);
            _samples++;
        }
        while (!_stop.Wait(_intervalMs));

        _ownAllocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
    }
}

/// <summary>What the sampler saw: the interval, the highest managed heap and process memory, how many samples, and the bytes the sampler allocated.</summary>
internal sealed record MemorySamples(int IntervalMs, long? PeakHeapBytes, long? PeakProcessBytes, long Samples, long OwnAllocatedBytes);

/// <summary>
/// The process's own memory as the OS counts it, which is noisy from run to run (the GC's budgets, the C library's
/// arenas, what the OS has paged out). Linux: anonymous plus shared-anonymous resident memory (<c>RssAnon + RssShmem</c>
/// from <c>/proc/self/status</c>), the same "private" the Memory Footprint page uses. Windows: private bytes
/// (<see cref="Process.PrivateMemorySize64"/>). Elsewhere (macOS): the resident set (<see cref="Environment.WorkingSet"/>),
/// which also counts mapped files.
/// </summary>
internal static class ProcessMemory
{
    public static string Kind { get; } = DescribeKind();

    public static (long Bytes, string Kind) Read()
    {
        if (OperatingSystem.IsLinux())
        {
            return (ReadLinuxPrivate(), Kind);
        }

        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();

            return (process.PrivateMemorySize64, Kind);
        }

        return (Environment.WorkingSet, Kind);
    }

    private static long ReadLinuxPrivate()
    {
        var kb = File.ReadLines("/proc/self/status")
            .Where(x => x.StartsWith("RssAnon:", StringComparison.Ordinal) || x.StartsWith("RssShmem:", StringComparison.Ordinal))
            .Select(x => x[(x.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim())
            .Sum(x => long.Parse(x[..x.IndexOf(' ', StringComparison.Ordinal)], CultureInfo.InvariantCulture));

        return kb * 1024;
    }

    private static string DescribeKind()
    {
        if (OperatingSystem.IsLinux())
        {
            return "linux-rss-anon-shmem";
        }

        return OperatingSystem.IsWindows() ? "windows-private-bytes" : "rss";
    }
}

/// <summary>The garbage collector's mode for this process, written with every result so runs under different settings are not mixed.</summary>
internal static class GcMode
{
    public static string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"{(GCSettings.IsServerGC ? "server" : "workstation")}{(GCSettings.LatencyMode == GCLatencyMode.Batch ? string.Empty : ", concurrent")}, {Environment.ProcessorCount} CPUs");

    /// <summary>A full, blocking, compacting collection, twice around the finalizers, so what is left is what the process still holds.</summary>
    public static void CollectFully()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }
}
