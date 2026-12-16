using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Warp.Core.Bridging;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// The topology graph over a window (§8.35), from existing rows only — no schema, no index, no write path. Jobs in
/// the window come from the <c>(Kind, CurrentState, CreateTime)</c> index one (kind, state) range at a time, newest
/// first and capped at <see cref="DefaultMaxJobRows"/>; parents outside the window by primary key (child → parent,
/// so no <c>SpawnedByJobId</c> index is needed); execution times from the terminal <c>JobLog</c>; recurring firings
/// from <c>RecurringJobLog.JobId</c>; endpoint requests from <c>EndpointCallLog.TraceId</c>. Two-step fetches only
/// (§5.2), id lists chunked under SQL Server's parameter limit.
/// </summary>
/// <typeparam name="TContext">The application's context type.</typeparam>
public sealed partial class TopologyQueryService<TContext> : ITopologyQueryService
    where TContext : DbContext
{
    public const int DefaultMaxJobRows = 20_000;

    // Every id list goes as ONE parameter (EF.Parameter: OPENJSON on SQL Server, = ANY(array) on PostgreSQL). EF's
    // default expands a list into one parameter per id, and SQL Server spent ~85 ms compiling each 2,000-id IN list
    // (measured, see the spec). Chunked anyway so no single statement carries an unbounded list.
    private const int ChunkSize = 5_000;

    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly WarpConfiguration _configuration;
    private readonly TopologyCache _cache;
    private readonly int _maxJobRows;
    private readonly int _maxAdapterRows;

    // This process's bridge registrations (#441): broker nodes and edges drawn per request, never cached; listeners
    // other processes run come from their job-type rows (RecordedListenerJobTypes).
    internal IReadOnlyCollection<BridgeSendEndpoint> BridgeSends { get; init; } = [];

    internal IReadOnlyCollection<BridgeListenerRegistration> BridgeListeners { get; init; } = [];

    public TopologyQueryService(TContext context, TimeProvider timeProvider, IOptions<WarpConfiguration> configuration)
        : this(context, timeProvider, configuration.Value, new TopologyCache(timeProvider), DefaultMaxJobRows, DefaultMaxAdapterRows)
    {
    }

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context and the process-wide cache.
    internal TopologyQueryService(DbContext context, TimeProvider timeProvider, WarpConfiguration configuration, TopologyCache cache, int maxJobRows, int maxAdapterRows)
    {
        _context = context;
        _timeProvider = timeProvider;
        _configuration = configuration;
        _cache = cache;
        _maxJobRows = maxJobRows;
        _maxAdapterRows = maxAdapterRows;
    }

    // The cache holds the whole graph per window; the application cut, the node cap and the comparison are applied
    // per request, so every view of one window shares one read.
    public async Task<TopologyModel> GetTopology(TopologyQuery query, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var window = TopologyWindow.Resolve(query, now, _configuration.JobExpirationTimeout);
        var previousWindow = TopologyWindow.Previous(query, window, now, _configuration.JobExpirationTimeout);

        var graph = await _cache.GetOrCreate(new TopologyCacheKey(window.From, window.To), x => Read(window, x), ct);
        var previous = previousWindow is { } p
            ? await _cache.GetOrCreate(new TopologyCacheKey(p.From, p.To), x => Read(p, x), ct)
            : null;

        var nameComparer = StoreKeyComparer.ForNames(_context);

        return BridgeTopology.Add(TopologyPostProcess.View(graph, previous, query.Application, nameComparer: nameComparer), BridgeSends, BridgeListeners, await RecordedListenerJobTypes(ct), nameComparer);
    }

    private static List<List<T>> Chunks<T>(IEnumerable<T> source) => [.. source.Chunk(ChunkSize).Select(x => x.ToList())];

    // The job types bridge listeners on any server produce (#441), from the rows each listener writes when it starts:
    // without them a dashboard-only process, which runs no listener, draws no queue a job was received from. A few
    // Statistic keys under one prefix, read on the primary key per request, like the Bridges page reads identities.
    private async Task<List<BridgeListenerJobType>> RecordedListenerJobTypes(CancellationToken ct)
    {
        // The value is a last-seen time (a running listener re-marks hourly); one unseen for the Bridges page's forget window
        // is a removed listener or job type, not an edge.
        var since = new DateTimeOffset(_timeProvider.GetUtcNow().UtcDateTime - BridgeListenerStates.ForgetAfter).ToUnixTimeMilliseconds();
        var keys = await _context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(BridgeListenerStats.JobTypePrefix))
            .Where(x => x.Value >= since)
            .Select(x => x.Key)
            .ToListAsync(ct);

        return [.. keys.Select(BridgeListenerStats.ParseJobType).OfType<BridgeListenerJobType>()];
    }

    private async Task<TopologyModel> Read(TopologyWindow window, CancellationToken ct)
    {
        var (jobs, truncated) = await LoadWindowJobs(window, ct);
        var coveredFrom = truncated && jobs.Count > 0 ? jobs.Min(x => x.CreateTime) : window.From;

        var loaded = jobs.Select(x => x.Id).ToHashSet();
        var outsideParents = await LoadParents(jobs, loaded, ct);
        var ancestorKinds = await LoadAncestorKinds(jobs, outsideParents, loaded, ct);
        var executions = await LoadExecutions(loaded, ct);

        var roots = jobs
            .Where(x => x.ParentJobId is null)
            .Where(x => x.SpawnedByJobId is null)
            .ToList();
        var recurring = await LoadRecurring(roots, ct);
        var webhookRuns = await LoadWebhookRuns(jobs, ct);
        var webhookStatuses = await LoadWebhookStatuses(coveredFrom, window.To, ct);
        var (adapterCalls, adapterTruncated) = await LoadAdapterCalls(coveredFrom, window.To, ct);

        // Endpoint requests are looked up for the traces that could start at one: root jobs not fired by a schedule,
        // and outbound calls (a request that calls out without publishing a job is still an entry point).
        var traces = roots
            .Where(x => !recurring.ContainsKey(x.Id))
            .Select(x => x.TraceId)
            .OfType<Guid>()
            .Concat(adapterCalls
                .Select(x => Guid.TryParseExact(x.TraceId, "N", out var trace) ? trace : (Guid?)null)
                .OfType<Guid>());
        var endpoints = await LoadEndpoints(traces, ct);

        // Counters are hourly: the keep ratio compares counters and rows over the whole hours around the covered window.
        var spanStart = new DateTime(coveredFrom.Year, coveredFrom.Month, coveredFrom.Day, coveredFrom.Hour, 0, 0, DateTimeKind.Utc);
        var lastHour = new DateTime(window.To.Year, window.To.Month, window.To.Day, window.To.Hour, 0, 0, DateTimeKind.Utc);
        var spanEnd = lastHour == window.To ? window.To : lastHour.AddHours(1);

        // Routes, adapters, job types and applications come from counter keys and from rows, and the database may hold two
        // spellings of one as the same name: one mapping, applied before anything is counted, keeps each name one node and one lane.
        var spellings = StoreKeySpellings.For(_context);
        jobs = jobs.ConvertAll(x => x with { Application = spellings.OfApplication(x.Application) });
        var endpointStats = await LoadEndpointStats(coveredFrom, window.To, spanStart, spanEnd, spellings, ct);
        endpoints = endpoints.ToDictionary(
            x => x.Key,
            x => (IReadOnlyList<TopologyEndpointCall>)[.. x.Value.Select(y => y with { Application = spellings.OfApplication(y.Application), RouteTemplate = spellings.Of(StoreKeyDimension.Route, TopologyGraphBuilder.EndpointName(y.Method, y.RouteTemplate)).Split(' ', 2)[^1] })]);
        var adapterSampling = await LoadAdapterSampling(spanStart, spanEnd, [.. adapterCalls.Select(x => x.AdapterName).Distinct(StringComparer.Ordinal)], spellings, ct);
        adapterCalls = adapterCalls.ConvertAll(x => x with
        {
            AdapterName = spellings.Of(StoreKeyDimension.Adapter, x.AdapterName),
            Operation = spellings.Of(StoreKeyDimension.Operation, x.Operation),
            Application = spellings.OfApplication(x.Application),
        });

        var (nodes, edges) = TopologyGraphBuilder.Build(new TopologyGraphInput
        {
            Jobs = jobs,
            OutsideParents = outsideParents,
            AncestorKinds = ancestorKinds,
            Executions = executions,
            RecurringByJob = recurring,
            EndpointCallsByTrace = endpoints,
            EndpointStats = endpointStats,
            AdapterCalls = adapterCalls,
            AdapterRowsTruncated = adapterTruncated,
            AdapterSampling = adapterSampling,
            WebhookRuns = webhookRuns,
            WebhookStatuses = webhookStatuses,
            Spellings = spellings,
        });

        var executors = await LoadExecutors(spanStart, window.To, spellings, ct);
        var badges = await LoadBadges(nodes, ct);

        return TopologyPostProcess.Enrich(
            new TopologyModel
            {
                From = window.From,
                To = window.To,
                CoveredFrom = coveredFrom,
                RetentionClamped = window.RetentionClamped,
                Truncated = truncated,
                AdapterRowsTruncated = adapterTruncated,
                MaxJobRows = _maxJobRows,
                RetentionSeconds = (long)_configuration.JobExpirationTimeout.TotalSeconds,
                Nodes = nodes,
                Edges = edges,
            },
            executors,
            badges,
            spellings);
    }

    // One query per (kind, state): each is an ordered range on (Kind, CurrentState, CreateTime) that stops after
    // the cap, where one query over all states would have to sort the whole window. Any row in the window's newest
    // N is in its own (kind, state) newest N, so merging and re-cutting is exact. Once N rows are held, the later
    // queries start at the oldest kept CreateTime: nothing older can make the cut, so memory stays near N.
    private async Task<(List<TopologyJobRow> Jobs, bool Truncated)> LoadWindowJobs(TopologyWindow window, CancellationToken ct)
    {
        var rows = new List<TopologyJobRow>();
        var floor = window.From;
        var truncated = false;
        foreach (var kind in (JobKind[])[JobKind.Job, JobKind.Message, JobKind.Batch])
        {
            foreach (var state in Enum.GetValues<State>())
            {
                rows.AddRange(await _context.Set<Job>()
                    .AsNoTracking()
                    .Where(x => x.Kind == kind)
                    .Where(x => x.CurrentState == state)
                    .Where(x => x.CreateTime >= floor)
                    .Where(x => x.CreateTime < window.To)
                    .OrderByDescending(x => x.CreateTime)
                    .Take(_maxJobRows + 1)
                    .Select(x =>
                        new TopologyJobRow(
                            x.Id,
                            x.Kind,
                            x.Type,
                            x.HandlerType,
                            x.CurrentState,
                            x.ParentJobId,
                            x.SpawnedByJobId,
                            x.TraceId,
                            x.CreateTime,
                            x.ScheduleTime,
                            x.Application,
                            x.Queue))
                    .ToListAsync(ct));

                if (rows.Count > _maxJobRows)
                {
                    rows.Sort(NewestFirst);
                    rows.RemoveRange(_maxJobRows, rows.Count - _maxJobRows);
                    floor = rows[^1].CreateTime;
                    truncated = true;
                }
            }
        }

        return (rows, truncated);
    }

    private static int NewestFirst(TopologyJobRow a, TopologyJobRow b)
    {
        var byTime = b.CreateTime.CompareTo(a.CreateTime);

        return byTime != 0 ? byTime : a.Id.CompareTo(b.Id);
    }

    private async Task<List<TopologyParentRow>> LoadParents(List<TopologyJobRow> jobs, HashSet<Guid> loaded, CancellationToken ct)
    {
        var missing = jobs
            .SelectMany(x => new[] { x.ParentJobId, x.SpawnedByJobId })
            .OfType<Guid>()
            .Where(x => !loaded.Contains(x))
            .Distinct();

        var parents = new List<TopologyParentRow>();
        foreach (var chunk in Chunks(missing))
        {
            parents.AddRange(await _context.Set<Job>()
                .AsNoTracking()
                .Where(x => EF.Parameter(chunk).Contains(x.Id))
                .Select(x =>
                    new TopologyParentRow(x.Id, x.Kind, x.Type, x.HandlerType, x.ParentJobId))
                .ToListAsync(ct));
        }

        return parents;
    }

    // A parent's identity depends on ITS parent's kind (a routed handler is named by its handler type), so the
    // kind of each grandparent that is not already loaded is read too.
    private async Task<Dictionary<Guid, JobKind>> LoadAncestorKinds(List<TopologyJobRow> jobs, List<TopologyParentRow> parents, HashSet<Guid> loaded, CancellationToken ct)
    {
        var known = parents.Select(x => x.Id).ToHashSet();
        var missing = parents
            .Select(x => x.ParentJobId)
            .Concat(jobs.Select(x => x.ParentJobId))
            .OfType<Guid>()
            .Where(x => !loaded.Contains(x))
            .Where(x => !known.Contains(x))
            .Distinct();

        var kinds = new Dictionary<Guid, JobKind>();
        foreach (var chunk in Chunks(missing))
        {
            var rows = await _context.Set<Job>()
                .AsNoTracking()
                .Where(x => EF.Parameter(chunk).Contains(x.Id))
                .Select(x =>
                    new { x.Id, x.Kind })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                kinds[row.Id] = row.Kind;
            }
        }

        return kinds;
    }

    // The worker stamps the handler's duration on the terminal JobLog; the latest one wins (retries), as on the
    // trace page (§8.28).
    private async Task<Dictionary<Guid, TopologyExecution>> LoadExecutions(HashSet<Guid> jobIds, CancellationToken ct)
    {
        var executions = new Dictionary<Guid, TopologyExecution>();
        foreach (var chunk in Chunks(jobIds))
        {
            var rows = await _context.Set<JobLog>()
                .AsNoTracking()
                .Where(x => EF.Parameter(chunk).Contains(x.JobId))
                .Where(x => x.DurationMs != null)
                .Select(x =>
                    new { x.JobId, x.Timestamp, x.DurationMs })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                if (!executions.TryGetValue(row.JobId, out var current) || row.Timestamp > current.Timestamp)
                {
                    executions[row.JobId] = new TopologyExecution(row.Timestamp, row.DurationMs!.Value);
                }
            }
        }

        return executions;
    }

    private async Task<Dictionary<Guid, string>> LoadRecurring(List<TopologyJobRow> roots, CancellationToken ct)
    {
        var links = new List<(Guid JobId, int RecurringJobId)>();
        foreach (var chunk in Chunks(roots.Select(x => (Guid?)x.Id)))
        {
            var rows = await _context.Set<RecurringJobLog>()
                .AsNoTracking()
                .Where(x => EF.Parameter(chunk).Contains(x.JobId))
                .Select(x =>
                    new { x.JobId, x.RecurringJobId })
                .ToListAsync(ct);
            links.AddRange(rows.Select(x => (x.JobId!.Value, x.RecurringJobId)));
        }

        if (links.Count == 0)
        {
            return [];
        }

        var definitionIds = links.Select(x => x.RecurringJobId).Distinct().ToList();
        var names = new Dictionary<int, string>();
        foreach (var chunk in Chunks(definitionIds))
        {
            var rows = await _context.Set<RecurringJob>()
                .AsNoTracking()
                .Where(x => EF.Parameter(chunk).Contains(x.Id))
                .Select(x =>
                    new { x.Id, x.Name })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                names[row.Id] = row.Name ?? $"recurring #{row.Id}";
            }
        }

        return links
            .Where(x => names.ContainsKey(x.RecurringJobId))
            .GroupBy(x => x.JobId)
            .ToDictionary(x => x.Key, x => names[x.First().RecurringJobId]);
    }

    private async Task<Dictionary<Guid, IReadOnlyList<TopologyEndpointCall>>> LoadEndpoints(IEnumerable<Guid> traces, CancellationToken ct)
    {
        var traceIds = traces
            .Distinct()
            .Select(x => (Guid?)x);

        var calls = new List<TopologyEndpointCall>();
        foreach (var chunk in Chunks(traceIds))
        {
            calls.AddRange(await _context.Set<EndpointCallLog>()
                .AsNoTracking()
                .Where(x => EF.Parameter(chunk).Contains(x.TraceId))
                .Select(x =>
                    new TopologyEndpointCall(x.Id, x.TraceId!.Value, x.Method, x.RouteTemplate, x.Application, x.Timestamp, x.Outcome, x.DurationMs))
                .ToListAsync(ct));
        }

        // Which of a trace's requests started a job or made a call is decided per job/call (TopologyGraphBuilder).
        return calls
            .GroupBy(x => x.TraceId)
            .ToDictionary(x => x.Key, x => (IReadOnlyList<TopologyEndpointCall>)[.. x.OrderBy(y => y.Timestamp)]);
    }
}
