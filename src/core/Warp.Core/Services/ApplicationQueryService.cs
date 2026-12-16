using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Warp.Core.Data.Entities;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// <see cref="IApplicationQueryService"/> over the user's <typeparamref name="TContext"/>. Reads the two
/// instance tables independently (<c>Server</c> + <c>ApplicationInstance</c>) with <c>AsNoTracking()</c> +
/// <c>.Select()</c> projections and merges them in memory into the unified <see cref="InstanceView"/> shape
/// (§5.2 two-step read, no cross-table SQL union). A single liveness window —
/// <c>WarpConfiguration.ApplicationInstanceStaleGrace</c> — classifies both server and non-server instances
/// as live/stale (servers heartbeat faster on the 3s server <c>Heartbeat</c>, but the same generous grace
/// still marks a healthy server live, so one window keeps the projection simple). Frontend applications come from
/// the stored client events through <see cref="ClientApplicationReader"/>.
/// </summary>
public class ApplicationQueryService<TContext> : IApplicationQueryService, IApplicationDeployQueryService
    where TContext : DbContext
{
    // Cap the per-instance lifecycle timeline so the detail page stays bounded; older rows remain within
    // the retention window until swept.
    private const int RecentEventsLimit = 50;

    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _liveThreshold;

    public ApplicationQueryService(TContext context, TimeProvider timeProvider, IOptions<WarpConfiguration> configuration)
        : this((DbContext)context, timeProvider, configuration)
    {
    }

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext.
    internal ApplicationQueryService(DbContext context, TimeProvider timeProvider, IOptions<WarpConfiguration> configuration)
    {
        _context = context;
        _timeProvider = timeProvider;
        _liveThreshold = configuration.Value.ApplicationInstanceStaleGrace;
    }

    public async Task<IReadOnlyList<ApplicationSummaryModel>> GetApplications(CancellationToken ct = default)
    {
        var instances = await LoadInstancesAsync(application: null, ct);
        var clients = await ClientApplicationReader.GetAll(_context, _timeProvider.GetUtcNow().UtcDateTime, ct);

        // One row per name: a frontend whose name is a process's, ignoring case, is that row's Client part, and its events
        // never count toward the instance totals.
        var instancesByName = instances.ToLookup(x => x.Application, StringComparer.Ordinal);
        var names = instancesByName
            .Select(x => x.Key)
            .ToList();
        var clientByName = names
            .Select(x => (Name: x, Client: FindClientName(clients.Keys, names, x)))
            .Where(x => x.Client is not null)
            .ToDictionary(x => x.Name, x => x.Client!, StringComparer.Ordinal);

        return
        [
            .. names
                .Select(x => (Name: x, Client: clientByName.GetValueOrDefault(x)))
                .Concat(clients.Keys
                    .Except(clientByName.Values, StringComparer.Ordinal)
                    .Select(x => (Name: x, Client: (string?)x)))
                .OrderBy(x => x.Name, StringComparer.Ordinal)
                .Select(x => Summarize(x.Name, [.. instancesByName[x.Name]], x.Client is null ? null : clients[x.Client])),
        ];
    }

    public async Task<ApplicationDetailModel?> GetApplicationDetail(string application, CancellationToken ct = default)
    {
        // Only the names of all, matched here: whether the database tells "Shop-Api" from "shop-api" depends on its collation.
        var names = await LoadInstanceNamesAsync(ct);
        var clientNames = await ClientApplicationReader.GetNames(_context, ct);
        var name = ClientApplicationReader.FindName(names, application);
        var clientName = clientNames.Find(x => string.Equals(x, application, StringComparison.Ordinal))
            ?? (name is null ? ClientApplicationReader.FindName(clientNames, application) : FindClientName(clientNames, names, name));
        var client = clientName is null
            ? null
            : await ClientApplicationReader.Get(_context, clientName, _timeProvider.GetUtcNow().UtcDateTime, ct);
        if (name is null && client is null)
        {
            return null;
        }

        var instances = name is null
            ? []
            : (await LoadInstancesAsync(name, ct)).FindAll(x => string.Equals(x.Application, name, StringComparison.Ordinal));

        return new ApplicationDetailModel
        {
            Name = name ?? client!.Name,
            Instances = instances,
            Versions = DistinctSorted(instances, x => x.Version),
            Environments = DistinctSorted(instances, x => x.Environment),
            Client = client,
        };
    }

    public async Task<ApplicationInstanceDetailModel?> GetInstanceDetail(string application, Guid instanceId, CancellationToken ct = default)
    {
        var instances = await LoadInstancesAsync(application, ct);

        var instance = instances.FirstOrDefault(x => x.Id == instanceId);
        if (instance is null)
        {
            return null;
        }

        var recentEvents = await _context.Set<ApplicationInstanceLog>()
            .AsNoTracking()
            .Where(x => x.InstanceId == instanceId)
            .OrderByDescending(x => x.Timestamp)
            .ThenByDescending(x => x.Id)
            .Take(RecentEventsLimit)
            .Select(x =>
                new ApplicationInstanceLogModel
                {
                    Id = x.Id,
                    InstanceId = x.InstanceId,
                    ApplicationName = x.ApplicationName,
                    Timestamp = x.Timestamp,
                    EventType = x.EventType,
                    Message = x.Message,
                })
            .ToListAsync(ct);

        return new ApplicationInstanceDetailModel
        {
            Instance = instance,
            RecentEvents = recentEvents,
        };
    }

    public async Task<IReadOnlyList<ApplicationDeployModel>> GetDeploys(string? application, DateTime? since, DateTime? until, CancellationToken ct = default)
    {
        var query = _context.Set<ApplicationDeploy>().AsNoTracking();

        if (application is not null)
        {
            query = query.Where(x => x.Application == application);
        }

        if (since is { } lower)
        {
            query = query.Where(x => x.FirstSeenAt >= lower);
        }

        if (until is { } upper)
        {
            query = query.Where(x => x.FirstSeenAt < upper);
        }

        var rows = await query
            .OrderByDescending(x => x.FirstSeenAt)
            .ThenBy(x => x.Application)
            .Take(IApplicationDeployQueryService.MaxDeploys)
            .Select(x =>
                new
                {
                    x.Id,
                    x.Application,
                    x.Version,
                    x.Environment,
                    x.FirstSeenAt,
                    x.InstanceId,
                    x.InstanceName,
                })
            .ToListAsync(ct);

        // The empty-string environment is the storage sentinel for "none" (it keeps the unique key NULL-free).
        return
        [
            .. rows.Select(x =>
                new ApplicationDeployModel
                {
                    Id = x.Id,
                    Application = x.Application,
                    Version = x.Version,
                    Environment = x.Environment.Length == 0 ? null : x.Environment,
                    FirstSeenAt = x.FirstSeenAt,
                    InstanceId = x.InstanceId,
                    InstanceName = x.InstanceName,
                }),
        ];
    }

    // No DISTINCT in the database: one that ignores case would keep one of two spellings.
    private async Task<List<string>> LoadInstanceNamesAsync(CancellationToken ct)
    {
        var servers = await _context.Set<Server>()
            .AsNoTracking()
            .Where(x => x.Application != null)
            .Select(x => x.Application!)
            .ToListAsync(ct);
        var others = await _context.Set<ApplicationInstance>()
            .AsNoTracking()
            .Select(x => x.ApplicationName)
            .ToListAsync(ct);

        return
        [
            .. servers
                .Concat(others)
                .Distinct(StringComparer.Ordinal),
        ];
    }

    // Reads Server rows (with a non-null Application — the feature is opt-in) and ApplicationInstance rows
    // separately, projects each into the unified InstanceView, and merges them in memory. A supplied
    // application scopes both reads to that name. IsLive is computed once against a single "now" snapshot.
    private async Task<List<InstanceView>> LoadInstancesAsync(string? application, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var liveFloor = now - _liveThreshold;

        var serverQuery = _context.Set<Server>()
            .AsNoTracking()
            .Where(x => x.Application != null);

        if (application is not null)
        {
            serverQuery = serverQuery.Where(x => x.Application == application);
        }

        var servers = await serverQuery
            .Select(x =>
                new
                {
                    x.Id,
                    x.Application,
                    x.ServerName,
                    x.StartedTime,
                    x.LastHeartbeatTime,
                    x.CpuUsagePercent,
                    x.ClockOffsetMs,
                    x.MemoryWorkingSetBytes,
                    x.Version,
                    x.Environment,
                })
            .ToListAsync(ct);

        var instanceQuery = _context.Set<ApplicationInstance>().AsNoTracking();

        if (application is not null)
        {
            instanceQuery = instanceQuery.Where(x => x.ApplicationName == application);
        }

        var nonServers = await instanceQuery
            .Select(x =>
                new
                {
                    x.Id,
                    x.ApplicationName,
                    x.MachineName,
                    x.StartedAt,
                    x.LastHeartbeatAt,
                    x.CpuUsagePercent,
                    x.MemoryWorkingSetBytes,
                    x.Version,
                    x.Environment,
                })
            .ToListAsync(ct);

        var result = new List<InstanceView>(servers.Count + nonServers.Count);

        foreach (var x in servers)
        {
            result.Add(new InstanceView
            {
                Id = x.Id,
                Application = x.Application!,
                MachineName = x.ServerName,
                StartedAt = x.StartedTime,
                LastHeartbeatAt = x.LastHeartbeatTime,
                CpuUsagePercent = x.CpuUsagePercent,
                ClockOffsetMs = x.ClockOffsetMs,
                MemoryWorkingSetBytes = x.MemoryWorkingSetBytes,
                IsServer = true,
                Version = x.Version,
                Environment = x.Environment,
                IsLive = x.LastHeartbeatTime > liveFloor,
            });
        }

        foreach (var x in nonServers)
        {
            result.Add(new InstanceView
            {
                Id = x.Id,
                Application = x.ApplicationName,
                MachineName = x.MachineName,
                StartedAt = x.StartedAt,
                LastHeartbeatAt = x.LastHeartbeatAt,
                CpuUsagePercent = x.CpuUsagePercent,
                MemoryWorkingSetBytes = x.MemoryWorkingSetBytes,
                IsServer = false,
                Version = x.Version,
                Environment = x.Environment,
                IsLive = x.LastHeartbeatAt > liveFloor,
            });
        }

        return result;
    }

    // The stored client name that is the client part of a process's application. With two processes that differ in case only,
    // a frontend that matches neither exactly belongs to the one FindName picks.
    private static string? FindClientName(IEnumerable<string> clients, List<string> applications, string application)
        => ClientApplicationReader.FindName(
            clients.Where(x => string.Equals(ClientApplicationReader.FindName(applications, x), application, StringComparison.Ordinal)),
            application);

    private static ApplicationSummaryModel Summarize(string name, List<InstanceView> instances, ClientApplicationModel? client)
    {
        var live = instances.Where(x => x.IsLive).ToList();

        var cpu = live.Where(x => x.CpuUsagePercent.HasValue).ToList();
        var memory = live.Where(x => x.MemoryWorkingSetBytes.HasValue).ToList();

        return new ApplicationSummaryModel
        {
            Name = name,
            InstanceCount = instances.Count,
            LiveInstanceCount = live.Count,
            TotalCpuUsagePercent = cpu.Count == 0 ? null : cpu.Sum(x => x.CpuUsagePercent!.Value),
            TotalMemoryWorkingSetBytes = memory.Count == 0 ? null : memory.Sum(x => x.MemoryWorkingSetBytes!.Value),
            Versions = DistinctSorted(instances, x => x.Version),
            Environments = DistinctSorted(instances, x => x.Environment),
            Client = client,
        };
    }

    private static IReadOnlyList<string> DistinctSorted(List<InstanceView> instances, Func<InstanceView, string?> selector)
    {
        return
        [
            .. instances
                .Select(selector)
                .Where(x => x is not null)
                .Select(x => x!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal),
        ];
    }
}
