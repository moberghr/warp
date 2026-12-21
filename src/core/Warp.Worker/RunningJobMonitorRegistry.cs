namespace Warp.Worker;

/// <summary>
/// The running-job monitors of this server's worker groups, one per group in either worker mode (rule 6.14),
/// added by the worker hosts as they start the groups. Per host, like <see cref="DispatcherRegistry"/>. Read by
/// <see cref="Services.IdleCollection"/> to learn whether any job is running, and by the heartbeat to report how
/// many are (#560), without anything on the job's path writing for it. Registered on every server; a server without
/// a worker has no monitor in it.
/// </summary>
internal sealed class RunningJobMonitorRegistry
{
    private readonly Lock _gate = new();
    private RunningJobMonitor[] _monitors = [];

    // The running-job count the heartbeat last wrote, so an unchanged count costs no statement. Only the heartbeat,
    // which runs one beat at a time, touches it.
    private int? _reported;
    private bool _gaugeFailing;

    /// <summary>How many monitors were added: one per worker group the hosts started.</summary>
    public int Count => Volatile.Read(ref _monitors).Length;

    /// <summary>Whether any group's monitor is watching a job (<see cref="RunningJobMonitor.IsWatching"/>).</summary>
    public bool AnyWatching
    {
        get
        {
            foreach (var monitor in Volatile.Read(ref _monitors))
            {
                if (monitor.IsWatching)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>How many jobs have a handler running now, summed over the groups (<see cref="RunningJobMonitor.RunningCount"/>).</summary>
    public int RunningJobCount
    {
        get
        {
            var count = 0;
            foreach (var monitor in Volatile.Read(ref _monitors))
            {
                count += monitor.RunningCount;
            }

            return count;
        }
    }

    /// <summary>Whether <paramref name="count"/> differs from the count last written (<see cref="Reported"/>).</summary>
    public bool IsUnreported(int count) => _reported != count;

    /// <summary>Records that <paramref name="count"/> was written, which ends a run of failed writes.</summary>
    public void Reported(int count)
    {
        _reported = count;
        _gaugeFailing = false;
    }

    /// <summary>Records a failed write; true for the first of a run, so it is logged once at Warning, not every beat.</summary>
    public bool GaugeWriteFailed()
    {
        var first = !_gaugeFailing;
        _gaugeFailing = true;

        return first;
    }

    public void Add(RunningJobMonitor monitor)
    {
        lock (_gate)
        {
            _monitors = [.. _monitors, monitor];
        }
    }
}
