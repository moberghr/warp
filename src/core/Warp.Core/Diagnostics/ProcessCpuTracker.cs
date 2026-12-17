using System.Runtime.InteropServices;

namespace Warp.Core.Diagnostics;

/// <summary>
/// Per-process, cross-iteration state for CPU % / working-set sampling. Scoped heartbeat instances
/// can't hold this themselves because they are disposed between iterations — the <c>_previousCpuTime</c>
/// delta would reset every few seconds and produce near-zero CPU % readings. Registered as a singleton
/// and shared by the server <c>Heartbeat</c> task and the non-server application heartbeat host.
/// Reads <see cref="Environment.WorkingSet"/> and <see cref="Environment.CpuUsage"/>: the same numbers as
/// <c>Process.WorkingSet64</c> / <c>TotalProcessorTime</c>, without building a <c>Process</c> on every beat (on
/// Linux that also read every thread's <c>/proc</c> stat file).
/// </summary>
internal sealed class ProcessCpuTracker
{
    private TimeSpan? _previousCpuTime;
    private DateTime _previousWallTime;

    public ProcessCpuTracker(TimeProvider time)
    {
        try
        {
            _previousCpuTime = Environment.CpuUsage.TotalTime;
        }
        catch
        {
            // Process metrics not available in this environment — Sample returns null.
        }

        _previousWallTime = time.GetUtcNow().UtcDateTime;
    }

    public Snapshot? Sample(DateTime now)
    {
        try
        {
            var workingSet = Environment.WorkingSet;
            double? cpuPercent = null;

            if (_previousCpuTime.HasValue)
            {
                var currentCpuTime = Environment.CpuUsage.TotalTime;
                var wallElapsed = (now - _previousWallTime).TotalMilliseconds;
                if (wallElapsed > 0)
                {
                    var cpuElapsed = (currentCpuTime - _previousCpuTime.Value).TotalMilliseconds;
                    cpuPercent = Math.Round(cpuElapsed / wallElapsed / Environment.ProcessorCount * 100, 1);
                }

                _previousCpuTime = currentCpuTime;
                _previousWallTime = now;
            }

            return new Snapshot(workingSet, cpuPercent);
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Auto)]
    public readonly record struct Snapshot(long WorkingSet, double? CpuPercent);
}
