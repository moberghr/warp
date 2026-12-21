using Microsoft.EntityFrameworkCore;
using Warp.Core.Bridging;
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

internal sealed class DashboardStatsService<TContext> : IDashboardStatsService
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

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext.
    internal DashboardStatsService(DbContext context, TimeProvider timeProvider)
    {
        _context = context;
        _timeProvider = timeProvider;
    }

    public async Task<DashboardStatistics> GetWarpStatus()
    {
        // One grouped count for every (kind, state), index-only on (Kind, CurrentState, CreateTime), instead of a
        // count per state. The Enqueued count needs its time predicate, so it is its own read, on the claim index.
        var counts = await _context.Set<Job>()
            .GroupBy(x =>
                new
                {
                    x.Kind,
                    x.CurrentState,
                })
            .Select(g =>
                new
                {
                    g.Key.Kind,
                    g.Key.CurrentState,
                    Count = g.Count(),
                })
            .ToListAsync();

        int Count(JobKind kind, params State[] states) => counts
            .Where(x => x.Kind == kind)
            .Where(x => states.Contains(x.CurrentState))
            .Sum(x => x.Count);

        int CountAll(JobKind kind) => counts
            .Where(x => x.Kind == kind)
            .Sum(x => x.Count);

        var created = await GetEnqueuedJobsCount();
        var servers = await _context.Set<Server>()
            .AsNoTracking()
            .Select(x =>
                new ServerIdentity
                {
                    Id = x.Id,
                    Name = x.ServerName,
                    Version = x.Version,
                    StartedTime = x.StartedTime,
                })
            .ToListAsync();
        var (runningJobs, unhandledJobTypes) = await GetServerStates(servers);

        var totalSucceeded = await GetCombinedStatValue(OutcomeStatKeys.Succeeded);
        var totalFailed = await GetCombinedStatValue(OutcomeStatKeys.Failed);
        var totalDeleted = await GetCombinedStatValue(OutcomeStatKeys.Deleted);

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
            Total = CountAll(JobKind.Job),
            Pending = created,
            Scheduled = Count(JobKind.Job, State.Scheduled),
            Created = created,
            Completed = Count(JobKind.Job, State.Completed),
            Failed = Count(JobKind.Job, State.Failed),
            Processing = Count(JobKind.Job, State.Processing),
            Servers = servers.Count,
            RunningJobs = runningJobs,
            Awaiting = Count(JobKind.Job, State.Awaiting),
            Deleted = Count(JobKind.Job, State.Deleted),
            Messages = Count(JobKind.Message, State.Enqueued, State.Awaiting, State.Processing, State.Scheduled),
            Batches = CountAll(JobKind.Batch) - Count(JobKind.Batch, State.Deleted),
            BatchesProcessing = Count(JobKind.Batch, State.Processing),
            BatchesCompleted = Count(JobKind.Batch, State.Completed),
            BatchesFailed = Count(JobKind.Batch, State.Failed),
            BatchesAwaiting = Count(JobKind.Batch, State.Awaiting),
            BatchesDeleted = Count(JobKind.Batch, State.Deleted),
            MessagesEnqueued = Count(JobKind.Message, State.Enqueued),
            MessagesProcessing = Count(JobKind.Message, State.Processing),
            MessagesCompleted = Count(JobKind.Message, State.Completed),
            MessagesFailed = Count(JobKind.Message, State.Failed),
            TotalSucceeded = totalSucceeded,
            TotalFailed = totalFailed,
            TotalDeleted = totalDeleted,
            TotalCreated = 0,
            AdapterRecordsDropped = adapterDropped,
            EndpointRecordsDropped = endpointDropped,
            ClientRecordsDropped = clientDropped,
            BridgeRecordsDropped = bridgeDropped,
            DatabaseConnection = GetSafeDatabaseConnection(),
            UnhandledJobTypes = unhandledJobTypes,
        };

        return model;
    }

    // The rows servers keep under the serverstate: prefix, of the servers still registered only: a row whose server is
    // gone (crashed and not yet cleaned up, or removed while the row's delete failed) is not read. One read gives the
    // heartbeat's running-job gauges (#560), summed, null while no server reports one (no server with a worker, or only
    // servers from before the gauge), and the job types a server found unfinished jobs of at its start and cannot run
    // (#558), by type.
    private async Task<(int? RunningJobs, List<UnhandledJobTypeModel> UnhandledJobTypes)> GetServerStates(List<ServerIdentity> servers)
    {
        var byId = servers.ToDictionary(x => x.Id);
        var live = servers
            .Select(x => ServerGaugeKeys.RunningJobs(x.Id))
            .ToHashSet(StringComparer.Ordinal);
        var rows = await _context.Set<Statistic>()
            .Where(x => x.Key.StartsWith(ServerGaugeKeys.Prefix))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync();
        var reported = rows
            .Where(x => live.Contains(x.Key))
            .ToList();
        var runningJobs = reported.Count == 0 ? (int?)null : (int)reported.Sum(x => x.Value);

        var unhandled = rows
            .Select(x => ReadUnhandledType(x.Key, x.Value, byId))
            .OfType<UnhandledRow>()
            .GroupBy(x => (x.Key.Kind, x.Key.Problem, x.Key.Name, x.Key.NameCut))
            .OrderBy(x => x.Key.Name, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Problem)
            .ThenBy(x => x.Key.Kind)
            .Select(x =>
                new UnhandledJobTypeModel
                {
                    Name = x.Key.Name,
                    NameCut = x.Key.NameCut,
                    Kind = x.Key.Kind == JobKind.Message ? "message" : "job",
                    Problem = ProblemToken(x.Key.Problem),
                    Servers = [.. x
                        .OrderBy(y => y.Server.Name, StringComparer.Ordinal)
                        .Select(y =>
                            new UnhandledJobTypeServerModel
                            {
                                Server = y.Server.Name,
                                Version = y.Server.Version,
                                CheckedAt = y.Server.StartedTime,
                                Jobs = ServerGaugeKeys.ReadUnhandledJobs(y.Jobs).Jobs,
                                JobsAtLeast = ServerGaugeKeys.ReadUnhandledJobs(y.Jobs).AtLeast,
                            }),
                    ],
                })
            .ToList();

        return (runningJobs, unhandled);
    }

    private static UnhandledRow? ReadUnhandledType(string key, long jobs, Dictionary<Guid, ServerIdentity> servers) =>
        ServerGaugeKeys.TryReadUnhandledType(key, out var read) && servers.TryGetValue(read.ServerId, out var server)
            ? new UnhandledRow(server, read, jobs)
            : null;

    private static string ProblemToken(UnhandledTypeProblem problem) => problem switch
    {
        UnhandledTypeProblem.TypeNotFound => "type-not-found",
        UnhandledTypeProblem.NoHandler => "no-handler",
        _ => "handler-not-found",
    };

    private sealed record UnhandledRow(ServerIdentity Server, UnhandledTypeKey Key, long Jobs);

    private sealed class ServerIdentity
    {
        public Guid Id { get; init; }

        public string Name { get; init; } = string.Empty;

        public string? Version { get; init; }

        public DateTime StartedTime { get; init; }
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
            .Where(x => x.Key.StartsWith(OutcomeStatKeys.SucceededBuckets) || x.Key.StartsWith(OutcomeStatKeys.FailedBuckets))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync();

        var pending = await _context.Set<Counter>()
            .Where(x => x.Key.StartsWith(OutcomeStatKeys.SucceededBuckets) || x.Key.StartsWith(OutcomeStatKeys.FailedBuckets))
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
            .Where(x => !x.Key.StartsWith(ServerGaugeKeys.Prefix))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync();

        var pending = await BucketKeyFilters.WithoutBucketKeys(_context.Set<Counter>(), x => x.Key)
            .GroupBy(x => x.Key)
            .Select(g => new { Key = g.Key, Value = (long)g.Sum(c => c.Value) })
            .ToListAsync();

        var merged = aggregated.Concat(pending)
            .Where(x => !IsHourlyKey(x.Key))
            .GroupBy(x => x.Key, StringComparer.Ordinal)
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

        var merged = aggregated.Concat(pending)
            .GroupBy(x => x.Key, StringComparer.Ordinal)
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

    // Enqueued and due, as the Enqueued list counts it. The state is a literal (rule 6.15) so SQL Server can read the
    // claim index, which holds only Enqueued rows; with the state as a parameter it scanned the clustered index.
    private async Task<int> GetEnqueuedJobsCount()
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        return await Jobs()
            .Where(x => x.CurrentState == State.Enqueued)
            .Where(x => x.ScheduleTime <= now)
            .CountAsync();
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

        // Only a running job of kind Job has a worker. Kind and state as literals let the read stay on the
        // (Kind, CurrentState, CreateTime) index's Processing range; nothing indexes CurrentWorkerId.
        var activeJob = await Jobs()
            .Where(j => j.CurrentState == State.Processing)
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
    /// Paged previous/next with no total: Warp's model does not index <c>JobLog.WorkerId</c> (every job
    /// would write to it, rule 6.15), so a COUNT read the whole of the largest table on every visit, on
    /// top of the page itself. A large installation can add the optional, documented
    /// <c>(WorkerId, Timestamp)</c> index (operations/optional-indexes.md), which this read then uses. The
    /// job types are read in a second query for just this page's jobs (§5.2) instead of a lookup inside
    /// the projection.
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
}
