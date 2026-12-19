using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Warp.Core;

namespace Warp.Worker.Services;

/// <summary>
/// Decides when this server collects after a burst (<see cref="WarpServerConfiguration.CollectWhenIdleAfter"/>):
/// once jobs have run and then none has run for that long, one collection, then nothing until jobs run again.
/// <para>
/// Whether a job is running is read from the worker groups' running-job monitors
/// (<see cref="RunningJobMonitorRegistry"/>, both worker modes): a monitor's loop runs while a job runs and for
/// at least one tick after any job, so <see cref="IdleCollectionTask"/>, checking twice per tick, sees every job
/// however short, and nothing on the job's path writes for it (rule 6.1). The idle time is counted from the first
/// check that found the loops ended, so it starts up to two ticks after the last job.
/// </para>
/// <para>
/// A singleton: the scoped task is created anew for every run, and the state lives here. Only the task's
/// <see cref="PerServerTaskLoop{TContext}"/> calls <see cref="Check"/>, one run at a time.
/// </para>
/// </summary>
internal sealed class IdleCollection
{
    private readonly Func<bool> _jobsRunning;
    private readonly IHeapCollector _collector;
    private readonly TimeProvider _time;
    private readonly TimeSpan? _after;
    private bool _ranSinceCollection;
    private long? _idleSince;

    public IdleCollection(
        RunningJobMonitorRegistry monitors,
        IHeapCollector collector,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider time,
        IOptions<WarpServerConfiguration> configuration)
        : this(() => monitors.AnyWatching, collector, time, configuration.Value.CollectWhenIdleAfter)
    {
    }

    internal IdleCollection(Func<bool> jobsRunning, IHeapCollector collector, TimeProvider time, TimeSpan? after)
    {
        _jobsRunning = jobsRunning;
        _collector = collector;
        _time = time;
        _after = after;
    }

    /// <summary>
    /// Collects if the server has been idle long enough since jobs last ran, and returns what the collection did;
    /// null when it did not collect.
    /// </summary>
    public HeapCollection? Check()
    {
        if (_after is not { } after)
        {
            return null;
        }

        if (_jobsRunning())
        {
            _ranSinceCollection = true;
            _idleSince = null;

            return null;
        }

        if (!_ranSinceCollection)
        {
            return null;
        }

        _idleSince ??= _time.GetTimestamp();
        if (_time.GetElapsedTime(_idleSince.Value) < after)
        {
            return null;
        }

        _ranSinceCollection = false;
        _idleSince = null;

        return _collector.Collect();
    }
}
