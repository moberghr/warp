using Microsoft.EntityFrameworkCore;
using Warp.Core.Bridging;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Models;

namespace Warp.Core.Services;

public interface IDashboardStatsService
{
    Task<DashboardStatistics> GetWarpStatus();

    Task<List<StatsHistoryPoint>> GetStatsHistory(int hours = 24);

    Task<List<CounterModel>> GetCounters();

    Task<List<CounterHistoryPoint>> GetCountersHistory(int hours = 24);

    Task<List<ServerModel>> GetServers();

    Task<int> GetServerCount();

    Task<ServerModel?> GetServerById(Guid serverId);

    Task<PagedList<ServerLogModel>> GetServerLogs(Guid serverId, BaseListRequest request, string? taskName = null);

    Task<List<ServerTaskSummary>> GetServerTaskSummaries(Guid serverId);

    Task<PagedSlice<WorkerJobLogModel>> GetWorkerJobLogs(Guid workerId, BaseListRequest request);

    Task<WorkerDetailModel?> GetWorkerById(Guid workerId);
}

public class DashboardStatsService<TContext> : IDashboardStatsService
    where TContext : DbContext
{
    /// <summary>
    /// Longest stats/counters-history window served: the default daily retention (90 days) plus a margin.
    /// The window comes from the query string, so it is clamped rather than trusted.
    /// </summary>
    private const int MaxHistoryHours = 92 * 24;

    /// <summary>
    /// Windows longer than this many days match any bucket key instead of one pattern per day, so the
    /// OR chain stays short.
    /// </summary>
    private const int MaxDayPatterns = 14;

    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;

    public DashboardStatsService(TContext context, TimeProvider timeProvider)
        : this((DbContext)context, timeProvider)
    {
    }

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext.
    internal DashboardStatsService(DbContext context, TimeProvider timeProvider)
    {
        _context = context;
        _timeProvider = timeProvider;
    }

    public async Task<DashboardStatistics> GetWarpStatus()
    {
        var total = await GetTotalJobsCount();
        var pending = await GetPendingJobsCount();
        var scheduled = await GetScheduledJobsCount();
        var created = await GetJobsCount(State.Enqueued);
        var completed = await GetJobsCount(State.Completed);
        var failed = await GetJobsCount(State.Failed);
        var processing = await GetProcessingJobsCount();

        var servers = await GetServerCount();
        var awaiting = await GetJobsCount(State.Awaiting);
        var deleted = await GetJobsCount(State.Deleted);
        var messages = await _context.Set<Job>()
            .Where(x => x.Kind == JobKind.Message)
            .Where(x => x.CurrentState == State.Enqueued
                || x.CurrentState == State.Awaiting
                || x.CurrentState == State.Processing
                || x.CurrentState == State.Scheduled)
            .CountAsync();
        var batches = await _context.Set<Job>()
            .Where(x => x.Kind == JobKind.Batch && x.CurrentState != State.Deleted)
            .CountAsync();

        // Per-state batch counts
        var batchStateCounts = await _context.Set<Job>()
            .Where(x => x.Kind == JobKind.Batch)
            .GroupBy(x => x.CurrentState)
            .Select(g => new { State = g.Key, Count = g.Count() })
            .ToListAsync();

        var batchesCompleted = batchStateCounts.Where(x => x.State == State.Completed).Sum(x => x.Count);
        var batchesFailed = batchStateCounts.Where(x => x.State == State.Failed).Sum(x => x.Count);
        var batchesDeleted = batchStateCounts.Where(x => x.State == State.Deleted).Sum(x => x.Count);

        var batchesProcessing = batchStateCounts.Where(x => x.State == State.Processing).Sum(x => x.Count);
        var batchesAwaiting = batchStateCounts.Where(x => x.State == State.Awaiting).Sum(x => x.Count);

        // Per-state message counts
        var messageStateCounts = await _context.Set<Job>()
            .Where(x => x.Kind == JobKind.Message)
            .GroupBy(x => x.CurrentState)
            .Select(g => new { State = g.Key, Count = g.Count() })
            .ToListAsync();

        var messagesEnqueued = messageStateCounts.Where(x => x.State == State.Enqueued).Sum(x => x.Count);
        var messagesProcessing = messageStateCounts.Where(x => x.State == State.Processing).Sum(x => x.Count);
        var messagesCompleted = messageStateCounts.Where(x => x.State == State.Completed).Sum(x => x.Count);
        var messagesFailed = messageStateCounts.Where(x => x.State == State.Failed).Sum(x => x.Count);

        var totalSucceeded = await GetCombinedStatValue("stats:succeeded");
        var totalFailed = await GetCombinedStatValue("stats:failed");
        var totalDeleted = await GetCombinedStatValue("stats:deleted");

        // Records dropped by the lossy pipelines in the last 24h (§8.19/§8.21/§8.27) — a health signal so a
        // saturated recording path is visible in-box, not only on the OTel meter. Windowed (not lifetime) so the
        // tile returns to zero as buckets age out.
        var droppedSince = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-24);
        var adapterDropped = await GetDroppedInWindow(DropPipeline.Adapter, droppedSince);
        var endpointDropped = await GetDroppedInWindow(DropPipeline.Endpoint, droppedSince);
        var clientDropped = await GetDroppedInWindow(DropPipeline.Client, droppedSince);
        var bridgeDropped = await GetDroppedInWindow(DropPipeline.Bridge, droppedSince);

        var model = new DashboardStatistics
        {
            Total = total,
            Pending = pending,
            Scheduled = scheduled,
            Created = created,
            Completed = completed,
            Failed = failed,
            Processing = processing,
            Servers = servers,
            Awaiting = awaiting,
            Deleted = deleted,
            Messages = messages,
            Batches = batches,
            BatchesProcessing = batchesProcessing,
            BatchesCompleted = batchesCompleted,
            BatchesFailed = batchesFailed,
            BatchesAwaiting = batchesAwaiting,
            BatchesDeleted = batchesDeleted,
            MessagesEnqueued = messagesEnqueued,
            MessagesProcessing = messagesProcessing,
            MessagesCompleted = messagesCompleted,
            MessagesFailed = messagesFailed,
            TotalSucceeded = totalSucceeded,
            TotalFailed = totalFailed,
            TotalDeleted = totalDeleted,
            TotalCreated = 0,
            AdapterRecordsDropped = adapterDropped,
            EndpointRecordsDropped = endpointDropped,
            ClientRecordsDropped = clientDropped,
            BridgeRecordsDropped = bridgeDropped,
            DatabaseConnection = GetSafeDatabaseConnection(),
        };

        return model;
    }

    public async Task<int> GetServerCount()
    {
        return await _context.Set<Server>().CountAsync();
    }

    public async Task<List<ServerModel>> GetServers()
    {
        var servers = await _context.Set<Server>()
            .OrderBy(s => s.StartedTime)
            .ThenBy(s => s.Id)
            .ToListAsync();

        var workers = await _context.Set<Worker>()
            .Include(w => w.WorkerGroup)
            .OrderBy(w => w.WorkerGroupId)
            .ThenBy(w => w.Id)
            .ToListAsync();

        var processingJobs = await _context.Set<Job>()
            .Where(x => x.CurrentState == State.Processing)
            .Where(x => x.CurrentWorkerId != null)
            .Select(x => new { x.CurrentWorkerId, x.Id, x.Type })
            .ToListAsync();

        // Not ToDictionary: in dispatcher mode a job carries its worker GROUP's id from the claim until
        // its first keep-alive, so several running jobs can share one id (and none of them is a worker's).
        var jobByWorker = processingJobs
            .DistinctBy(j => j.CurrentWorkerId)
            .ToDictionary(j => j.CurrentWorkerId!.Value);

        var workersByServer = workers
            .GroupBy(w => w.ServerId)
            .ToDictionary(g => g.Key, g => g.ToList());

        return servers.ConvertAll(s => new ServerModel
        {
            Id = s.Id,
            ServerName = s.ServerName,
            Application = s.Application,
            StartedTime = s.StartedTime,
            LastHeartbeatTime = s.LastHeartbeatTime,
            ServiceCount = s.ServiceCount,
            CpuUsagePercent = s.CpuUsagePercent,
            ClockOffsetMs = s.ClockOffsetMs,
            MemoryWorkingSetBytes = s.MemoryWorkingSetBytes,
            PausedAt = s.PausedAt,
            Workers = workersByServer.GetValueOrDefault(s.Id, [])
                .ConvertAll(w =>
                {
                    jobByWorker.TryGetValue(w.Id, out var activeJob);
                    return new WorkerModel
                    {
                        WorkerId = w.Id,
                        StartedTime = w.StartedTime,
                        LastHeartbeatTime = w.LastHeartbeatTime,
                        CurrentJobId = activeJob?.Id,
                        CurrentJobType = activeJob?.Type,
                        Queues = w.WorkerGroup?.Queues,
                        PollingIntervalMs = w.WorkerGroup?.PollingIntervalMs,
                        WorkerGroupId = w.WorkerGroupId,
                        WorkerGroupPausedAt = w.WorkerGroup?.PausedAt,
                    };
                }),
        });
    }

    public async Task<ServerModel?> GetServerById(Guid serverId)
    {
        var server = await _context.Set<Server>()
            .Where(s => s.Id == serverId)
            .FirstOrDefaultAsync();

        if (server == null)
        {
            return null;
        }

        var workers = await _context.Set<Worker>()
            .Include(w => w.WorkerGroup)
            .Where(w => w.ServerId == serverId)
            .OrderBy(w => w.WorkerGroupId)
            .ThenBy(w => w.Id)
            .ToListAsync();

        var processingJobs = await _context.Set<Job>()
            .Where(x => x.CurrentState == State.Processing && x.CurrentWorkerId != null)
            .Select(x => new { x.CurrentWorkerId, x.Id, x.Type })
            .ToListAsync();

        // Not ToDictionary: in dispatcher mode a job carries its worker GROUP's id from the claim until
        // its first keep-alive, so several running jobs can share one id (and none of them is a worker's).
        var jobByWorker = processingJobs
            .DistinctBy(j => j.CurrentWorkerId)
            .ToDictionary(j => j.CurrentWorkerId!.Value);

        return new ServerModel
        {
            Id = server.Id,
            ServerName = server.ServerName,
            Application = server.Application,
            StartedTime = server.StartedTime,
            LastHeartbeatTime = server.LastHeartbeatTime,
            ServiceCount = server.ServiceCount,
            CpuUsagePercent = server.CpuUsagePercent,
            ClockOffsetMs = server.ClockOffsetMs,
            MemoryWorkingSetBytes = server.MemoryWorkingSetBytes,
            PausedAt = server.PausedAt,
            Workers = workers.ConvertAll(w =>
            {
                jobByWorker.TryGetValue(w.Id, out var activeJob);
                return new WorkerModel
                {
                    WorkerId = w.Id,
                    StartedTime = w.StartedTime,
                    LastHeartbeatTime = w.LastHeartbeatTime,
                    CurrentJobId = activeJob?.Id,
                    CurrentJobType = activeJob?.Type,
                    Queues = w.WorkerGroup?.Queues,
                    PollingIntervalMs = w.WorkerGroup?.PollingIntervalMs,
                    WorkerGroupId = w.WorkerGroupId,
                    WorkerGroupPausedAt = w.WorkerGroup?.PausedAt,
                };
            }),
        };
    }

    public async Task<List<ServerTaskSummary>> GetServerTaskSummaries(Guid serverId)
    {
        // The cluster-wide tasks (rule 6.23) are shared by every server, so each server's page lists them,
        // with the server that last ran them and the one running them now. The heartbeat is not a task on
        // this list: the server's own last-heartbeat time is its record.
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        return await _context.Set<ClusterTask>()
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new ServerTaskSummary
            {
                TaskName = x.Name,
                IntervalSeconds = x.IntervalSeconds,
                LastStatus = x.LastStatus,
                LastMessage = x.LastMessage,
                LastRun = x.LastRunAt,
                LastDurationMs = x.LastDurationMs,
                ClusterWide = true,
                NextRunAt = x.NextRunAt,
                LastServerId = x.LastServerId,
                RunningOn = x.LeaseUntil > now ? x.ClaimedBy : null,
            })
            .ToListAsync();
    }

    public async Task<PagedList<ServerLogModel>> GetServerLogs(Guid serverId, BaseListRequest request, string? taskName = null)
    {
        var query = _context.Set<ServerLog>()
            .Where(x => x.ServerId == serverId);

        if (taskName != null)
        {
            query = query.Where(x => x.TaskName == taskName);
        }

        return await query
            .OrderByDescending(x => x.Timestamp)
            .Select(x => new ServerLogModel
            {
                Id = x.Id,
                TaskName = x.TaskName ?? "Server",
                Status = x.Status,
                Message = x.Message,
                Timestamp = x.Timestamp,
                DurationMs = x.DurationMs,
            })
            .ToPagedListAsync(request);
    }

    public async Task<List<StatsHistoryPoint>> GetStatsHistory(int hours = 24)
    {
        hours = Math.Clamp(hours, 1, MaxHistoryHours);
        var since = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-hours);

        var aggregated = await _context.Set<Statistic>()
            .Where(x => x.Key.StartsWith("stats:succeeded:") || x.Key.StartsWith("stats:failed:"))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync();

        var pending = await _context.Set<Counter>()
            .Where(x => x.Key.StartsWith("stats:succeeded:") || x.Key.StartsWith("stats:failed:"))
            .GroupBy(x => x.Key)
            .Select(g => new { Key = g.Key, Value = (long)g.Sum(c => c.Value) })
            .ToListAsync();

        // Merge both into a single list
        var hourlyStats = aggregated.Concat(pending)
            .GroupBy(x => x.Key)
            .Select(g => new { Key = g.Key, Value = g.Sum(x => x.Value) })
            .ToList();

        // Parse tiered keys — "stats:succeeded:2026-03-28-14" (legacy hourly) or "stats:succeeded:d1:2026-03-28"
        // (rolled to daily, §8.30) — into hour + metric. Fine/daily buckets down-bin to their hour and same-hour
        // values accumulate, so a rolled-up window past the hourly retention still charts.
        var points = new Dictionary<DateTime, StatsHistoryPoint>();

        foreach (var stat in hourlyStats)
        {
            if (!MetricTiers.TryClassifyKey(stat.Key, out var baseKey, out _, out var bucketStart))
            {
                continue;
            }

            var hour = new DateTime(bucketStart.Year, bucketStart.Month, bucketStart.Day, bucketStart.Hour, 0, 0, DateTimeKind.Utc);
            if (hour < since)
            {
                continue;
            }

            if (!points.TryGetValue(hour, out var point))
            {
                point = new StatsHistoryPoint { Hour = hour };
                points[hour] = point;
            }

            // baseKey is "stats:succeeded" or "stats:failed".
            if (baseKey.EndsWith(":succeeded", StringComparison.Ordinal))
            {
                point.Succeeded += stat.Value;
            }
            else if (baseKey.EndsWith(":failed", StringComparison.Ordinal))
            {
                point.Failed += stat.Value;
            }
        }

        return [.. points.Values.OrderBy(p => p.Hour)];
    }

    private async Task<long> GetCombinedStatValue(string key)
    {
        var aggregated = await _context.Set<Statistic>()
            .Where(x => x.Key == key)
            .Select(x => x.Value)
            .FirstOrDefaultAsync();

        var pending = await _context.Set<Counter>()
            .Where(x => x.Key == key)
            .SumAsync(x => x.Value);

        return aggregated + pending;
    }

    // Sums the tiered warpsys:records-dropped:{pipeline} history buckets whose bucket-start falls on/after
    // <paramref name="since"/>, across both folded Statistic rows and not-yet-folded Counter rows (§8.30 tier
    // parse via MetricTiers). Windowed so a transient old drop ages out of the dashboard tile.
    private async Task<long> GetDroppedInWindow(DropPipeline pipeline, DateTime since)
    {
        var prefix = DroppedRecordKeys.Base(pipeline) + ":";

        var stats = await _context.Set<Statistic>()
            .Where(x => x.Key.StartsWith(prefix))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync();

        var pending = await _context.Set<Counter>()
            .Where(x => x.Key.StartsWith(prefix))
            .GroupBy(x => x.Key)
            .Select(g => new { Key = g.Key, Value = g.Sum(c => c.Value) })
            .ToListAsync();

        long total = 0;
        foreach (var row in stats)
        {
            if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart >= since)
            {
                total += row.Value;
            }
        }

        foreach (var row in pending)
        {
            if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart >= since)
            {
                total += row.Value;
            }
        }

        return total;
    }

    public async Task<List<CounterModel>> GetCounters()
    {
        // Merge aggregated Statistic rows with pending Counter rows so the page reflects the
        // same view as the dashboard's metric cards (which use GetCombinedStatValue per key).
        // Time-bucket keys are most of both tables and none of them are shown here, so they are
        // dropped in SQL; IsHourlyKey below still has the exact word.
        // The bridge's identity and gauge rows hold timestamps and readings, not counts; the Bridges page shows them.
        var aggregated = await BucketKeyFilters.WithoutBucketKeys(_context.Set<Statistic>(), x => x.Key)
            .Where(x => !x.Key.StartsWith(BridgeListenerStats.IdentityPrefix))
            .Where(x => !x.Key.StartsWith(BridgeListenerStats.JobTypePrefix))
            .Where(x => !x.Key.StartsWith(BridgeListenerStats.SendIdentityPrefix))
            .Where(x => !x.Key.StartsWith(BridgeListenerStats.GaugePrefix))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync();

        var pending = await BucketKeyFilters.WithoutBucketKeys(_context.Set<Counter>(), x => x.Key)
            .GroupBy(x => x.Key)
            .Select(g => new { Key = g.Key, Value = (long)g.Sum(c => c.Value) })
            .ToListAsync();

        // The page groups rows by the names in their keys, exactly: one queue's wait and backlog keys can be stored
        // under different spellings of it, so each name gets one here.
        var spellings = StoreKeySpellings.For(_context);
        var merged = aggregated.Concat(pending)
            .Where(x => !IsHourlyKey(x.Key))
            .GroupBy(x => spellings.OfKey(x.Key), StoreKeyComparer.For(_context))
            .Select(g => new CounterModel { Key = g.Key, Value = g.Sum(x => x.Value) })
            .OrderBy(x => x.Key, StringComparer.Ordinal);

        return [.. merged];
    }

    /// <summary>
    /// Hourly bucket keys (e.g. <c>stats:succeeded:2026-05-07-10</c>) are internal accounting for
    /// the historical chart, not user-facing counters. The Counters page table only shows
    /// rolled-up keys; the Counters chart consumes the hourly rows via <see cref="GetCountersHistory"/>.
    /// </summary>
    private static bool IsHourlyKey(string key) => TryParseHourlyKey(key, out _, out _);

    // Recognizes any time-bucketed key across the retention tiers (§8.30) — fine/hourly/daily, marked or legacy
    // unmarked — and reports its family base-key and the HOUR its bucket falls in (fine buckets down-bin to their
    // hour so the chart stays hourly-resolution; a daily bucket reports midnight of its day). Non-bucket keys
    // (lifetime totals, pct, qbacklog) return false, so they stay out of the chart and in the counters table.
    private static bool TryParseHourlyKey(string key, out string baseKey, out DateTime hour)
    {
        hour = default;

        if (!MetricTiers.TryClassifyKey(key, out baseKey, out _, out var bucketStart))
        {
            return false;
        }

        hour = new DateTime(bucketStart.Year, bucketStart.Month, bucketStart.Day, bucketStart.Hour, 0, 0, DateTimeKind.Utc);

        return true;
    }

    public async Task<List<CounterHistoryPoint>> GetCountersHistory(int hours = 24)
    {
        // All hourly buckets within the window, merged from Statistic + pending Counter rows so
        // a freshly-written counter row shows up immediately even if the aggregator hasn't run.
        hours = Math.Clamp(hours, 1, MaxHistoryHours);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var since = now.AddHours(-hours);

        // Only the buckets dated inside the window are read: the table holds every retained bucket
        // of every family (90 days of daily ones by default). The exact hour cut is applied below.
        var bucketPatterns = BucketKeyFilters.ForWindow(since, now, MaxDayPatterns);
        var aggregated = await BucketKeyFilters.WhereKeyLikeAny(_context.Set<Statistic>(), x => x.Key, bucketPatterns)
            .Where(x => !EF.Functions.Like(x.Key, "%:pcth:%"))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync();

        var pending = await BucketKeyFilters.WhereKeyLikeAny(_context.Set<Counter>(), x => x.Key, bucketPatterns)
            .Where(x => !EF.Functions.Like(x.Key, "%:pcth:%"))
            .GroupBy(x => x.Key)
            .Select(g => new { Key = g.Key, Value = (long)g.Sum(c => c.Value) })
            .ToListAsync();

        var spellings = StoreKeySpellings.For(_context);
        var merged = aggregated.Concat(pending)
            .GroupBy(x => x.Key, StoreKeyComparer.For(_context))
            .Select(g => new { Key = g.Key, Value = g.Sum(x => x.Value) });

        var buckets = new Dictionary<(string Key, DateTime Hour), long>();
        foreach (var row in merged)
        {
            if (!TryParseHourlyKey(row.Key, out var baseKey, out var hour)
                || hour < since
                || baseKey.Contains(":pcth:", StringComparison.Ordinal))
            {
                // pcth latency-histogram buckets are internal (like lifetime pct) — kept out of the counter chart.
                continue;
            }

            // Two buckets of one counter can be stored under different spellings of its name.
            baseKey = spellings.OfKey(baseKey);

            // Fine (5-min) buckets in the same hour collapse to one hourly chart point per base-key (§8.30).
            buckets[(baseKey, hour)] = buckets.GetValueOrDefault((baseKey, hour)) + row.Value;
        }

        return
        [
            .. buckets
                .Select(kv => new CounterHistoryPoint { Hour = kv.Key.Hour, Key = kv.Key.Key, Value = kv.Value })
                .OrderBy(p => p.Hour)
                .ThenBy(p => p.Key, StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// Base query that returns only actual jobs (excludes messages and batches).
    /// </summary>
    private IQueryable<Job> Jobs()
    {
        return _context.Set<Job>().Where(j => j.Kind == JobKind.Job);
    }

    private async Task<int> GetTotalJobsCount()
    {
        return await Jobs().CountAsync();
    }

    private async Task<int> GetPendingJobsCount()
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        return await Jobs()
            .Where(x => x.ScheduleTime < now)
            .CountAsync();
    }

    private async Task<int> GetScheduledJobsCount()
    {
        return await Jobs()
            .Where(x => x.CurrentState == State.Scheduled)
            .CountAsync();
    }

    private async Task<int> GetJobsCount(State state)
    {
        var query = Jobs()
            .Where(x => x.CurrentState == state);

        if (state == State.Enqueued)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            query = query.Where(x => x.ScheduleTime <= now);
        }

        return await query.CountAsync();
    }

    private string? GetSafeDatabaseConnection() =>
        DatabaseConnectionDescriptor.Describe(_context.Database.ProviderName, _context.Database.GetConnectionString());

    public async Task<WorkerDetailModel?> GetWorkerById(Guid workerId)
    {
        var worker = await _context.Set<Worker>()
            .Include(w => w.WorkerGroup)
            .Where(w => w.Id == workerId)
            .FirstOrDefaultAsync();

        if (worker == null)
        {
            return null;
        }

        var server = await _context.Set<Server>()
            .Where(s => s.Id == worker.ServerId)
            .FirstOrDefaultAsync();

        var activeJob = await _context.Set<Job>()
            .Where(j => j.CurrentWorkerId == workerId)
            .Select(j => new { j.Id, j.Type })
            .FirstOrDefaultAsync();

        return new WorkerDetailModel
        {
            WorkerId = worker.Id,
            StartedTime = worker.StartedTime,
            LastHeartbeatTime = worker.LastHeartbeatTime,
            CurrentJobId = activeJob?.Id,
            CurrentJobType = activeJob?.Type,
            Queues = worker.WorkerGroup?.Queues,
            PollingIntervalMs = worker.WorkerGroup?.PollingIntervalMs,
            ServerPausedAt = server?.PausedAt,
            WorkerGroupId = worker.WorkerGroupId,
            WorkerGroupPausedAt = worker.WorkerGroup?.PausedAt,
            ServerId = worker.ServerId,
            ServerName = server?.ServerName ?? "Unknown",
        };
    }

    /// <summary>
    /// One page of the log rows a worker wrote, newest first, with each row's job type.
    /// </summary>
    /// <remarks>
    /// Paged previous/next with no total: nothing indexes <c>JobLog.WorkerId</c>, so a COUNT read the
    /// whole of the largest table on every visit, on top of the page itself. The job types are read in
    /// a second query for just this page's jobs (§5.2) instead of a lookup inside the projection.
    /// </remarks>
    public async Task<PagedSlice<WorkerJobLogModel>> GetWorkerJobLogs(Guid workerId, BaseListRequest request)
    {
        var page = await _context.Set<JobLog>()
            .Where(x => x.WorkerId == workerId)
            .OrderByDescending(x => x.Timestamp)
            .ThenByDescending(x => x.Id)
            .Select(x =>
                new WorkerJobLogModel
                {
                    Id = x.Id,
                    JobId = x.JobId,
                    EventType = x.EventType,
                    Timestamp = x.Timestamp,
                    Level = x.Level,
                    Message = x.Message,
                    Exception = x.Exception,
                    DurationMs = x.DurationMs,
                })
            .ToPagedSliceAsync(request);

        var jobIds = page.Items
            .Select(x => x.JobId)
            .Distinct()
            .ToList();
        var types = await _context.Set<Job>()
            .Where(x => jobIds.Contains(x.Id))
            .Select(x =>
                new
                {
                    x.Id,
                    x.Type,
                })
            .ToDictionaryAsync(x => x.Id, x => x.Type);

        foreach (var row in page.Items)
        {
            row.JobType = types.GetValueOrDefault(row.JobId);
        }

        return page;
    }

    private async Task<int> GetProcessingJobsCount()
    {
        return await Jobs()
            .Where(x => x.CurrentState == State.Processing)
            .CountAsync();
    }
}
