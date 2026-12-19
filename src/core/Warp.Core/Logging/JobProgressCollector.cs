using System.Collections.Concurrent;
using Warp.Core.Data.Entities;
using Warp.Core.Services;

namespace Warp.Core.Logging;

internal class JobProgressCollector
{
    public Guid JobId { get; set; }

    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public Guid? WorkerId { get; set; }

    // Created by the first report: most handlers report none, and an empty ConcurrentDictionary still
    // allocated its buckets for every job.
    private ConcurrentDictionary<string, int>? _current;
    private readonly Dictionary<string, int> _lastDrained = [];
    private readonly Lock _drainLock = new();

    public void Report(string name, int percent)
    {
        LazyInitializer.EnsureInitialized(ref _current)[name] = percent;
    }

    public List<JobLog> Drain()
    {
        // Hot path: jobs that don't call ReportProgress hit this every monitor tick.
        // Skip the lock + allocation when there's nothing to drain.
        var current = Volatile.Read(ref _current);
        if (current is null || current.IsEmpty)
        {
            return [];
        }

        lock (_drainLock)
        {
            var rows = new List<JobLog>();
            var now = TimeProvider.GetUtcNow().UtcDateTime;
            foreach (var kvp in current)
            {
                if (_lastDrained.TryGetValue(kvp.Key, out var last) && last == kvp.Value)
                {
                    continue;
                }

                _lastDrained[kvp.Key] = kvp.Value;
                rows.Add(new JobLog
                {
                    JobId = JobId,
                    EventType = JobLogEventTypes.Progress,
                    Timestamp = now,
                    Level = "Information",
                    Message = string.Empty,
                    Name = kvp.Key,
                    Value = (short)kvp.Value,
                    WorkerId = WorkerId,
                });
            }

            return rows;
        }
    }
}
