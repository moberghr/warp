using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Core.Services;

namespace Warp.Worker;

/// <summary>
/// Finds the job types this server has unfinished jobs of and cannot run (#558): a type renamed or removed by a deploy,
/// a type left without a handler, or a routed message's handler class renamed or removed. It reports them (a Warning,
/// and <see cref="ServerGaugeKeys.UnhandledType"/> rows the dashboard reads) and changes no job: a worker that claims
/// one still fails it, as it always did.
/// <para>
/// Jobs are looked for on the queues this server's worker groups drain, so the jobs of another application sharing the
/// database are not reported; unrouted messages on every queue, because the message router claims those from all of
/// them. Two grouped reads (one per kind), each under <see cref="ReadTimeout"/>; a read that fails or times out gives
/// up with one Debug line and writes nothing, and none takes a lock on SQL Server (read uncommitted, a report).
/// </para>
/// </summary>
internal sealed class UnhandledJobTypeCheck
{
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly IServiceProviderIsService _services;
    private readonly ILogger<UnhandledJobTypeCheck> _logger;

    public UnhandledJobTypeCheck(IServiceProviderIsService services, ILogger<UnhandledJobTypeCheck> logger)
    {
        _services = services;
        _logger = logger;
    }

    /// <summary>Checks and stores the report of <paramref name="serverId"/>; null when the read gave up.</summary>
    public async Task<IReadOnlyList<UnhandledJobTypeFinding>?> RunAsync(DbContext context, Guid serverId, IReadOnlyCollection<string> queues, CancellationToken ct)
    {
        List<StoredJobType> stored;
        try
        {
            stored = await ReadAsync(context, queues, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Warp did not check the job types of the unfinished jobs: the read failed or took longer than {Timeout}.", ReadTimeout);

            return null;
        }

        var findings = stored
            .Select(x => (Problem: ProblemOf(x), Row: x))
            .Where(x => x.Problem != null)
            .GroupBy(x => (Problem: x.Problem!.Value, Name: NameOf(x.Problem!.Value, x.Row)))
            .Select(x => new UnhandledJobTypeFinding(x.Key.Problem, x.Key.Name, x.Sum(y => (long)y.Row.Count)))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .ToList();

        try
        {
            await StoreAsync(context, serverId, findings, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The log below still reports them; only the dashboard line is missing.
            _logger.LogDebug(ex, "Warp could not store the job types this server cannot run for the dashboard.");
        }

        if (findings.Count > 0)
        {
            _logger.LogWarning(
                "{Count} job types have unfinished jobs this server cannot run (renamed or removed by a deploy?): {Types}. These jobs fail when this server claims them.",
                findings.Count,
                string.Join("; ", findings.Select(Describe)));
        }

        return findings;
    }

    // The unfinished jobs this server would claim: its queues, every state a job waits or runs in.
    internal static IQueryable<StoredJobType> JobsQuery(DbContext context, IReadOnlyCollection<string> queues) =>
        context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Kind == JobKind.Job)
            .Where(x => x.CurrentState == State.Enqueued || x.CurrentState == State.Scheduled || x.CurrentState == State.Awaiting || x.CurrentState == State.Processing)
            .Where(x => queues.Contains(x.Queue))
            .GroupBy(x => new { x.Type, x.HandlerType })
            .Select(x =>
                new StoredJobType
                {
                    Kind = JobKind.Job,
                    Type = x.Key.Type,
                    HandlerType = x.Key.HandlerType,
                    Count = x.Count(),
                });

    // A message is routed by any server's router, whatever its queue; once routed its children carry the work.
    internal static IQueryable<StoredJobType> MessagesQuery(DbContext context) =>
        context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Kind == JobKind.Message)
            .Where(x => x.CurrentState == State.Enqueued || x.CurrentState == State.Scheduled || x.CurrentState == State.Awaiting)
            .GroupBy(x => x.Type)
            .Select(x =>
                new StoredJobType
                {
                    Kind = JobKind.Message,
                    Type = x.Key,
                    Count = x.Count(),
                });

    private static async Task<List<StoredJobType>> ReadAsync(DbContext context, IReadOnlyCollection<string> queues, CancellationToken ct)
    {
        var timeout = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(ReadTimeout);

        // SQL Server without read-committed snapshot would make a scan wait on every row a worker holds; the report
        // needs no committed read. PostgreSQL never blocks a read (and reads uncommitted as committed); SQLite takes
        // its write lock for any transaction, so it reads without one.
        var transaction = IsSqlServer(context)
            ? await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadUncommitted, ct)
            : null;
        try
        {
            var jobs = await JobsQuery(context, queues).ToListAsync(ct);
            var messages = await MessagesQuery(context).ToListAsync(ct);

            return [.. jobs, .. messages];
        }
        finally
        {
            if (transaction != null)
            {
                await transaction.DisposeAsync();
            }

            context.Database.SetCommandTimeout(timeout);
        }
    }

    private static async Task StoreAsync(DbContext context, Guid serverId, List<UnhandledJobTypeFinding> findings, CancellationToken ct)
    {
        var prefix = ServerGaugeKeys.UnhandledTypes(serverId);
        await using var transaction = await context.Database.BeginTransactionAsync(ct);

        // A restart under the same ServerId replaces the earlier report.
        await context.Set<Statistic>()
            .Where(x => x.Key.StartsWith(prefix))
            .ExecuteDeleteAsync(ct);

        var rows = findings
            .Select(x =>
                new Statistic
                {
                    Key = ServerGaugeKeys.UnhandledType(serverId, x.Problem, x.Name),
                    Value = x.Jobs,
                })
            .DistinctBy(x => x.Key, StringComparer.Ordinal);
        context.Set<Statistic>().AddRange(rows);
        await context.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        context.ChangeTracker.Clear();
    }

    private static bool IsSqlServer(DbContext context) =>
        context.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true;

    private static string NameOf(UnhandledTypeProblem problem, StoredJobType row) =>
        WarpTelemetry.GetShortTypeName(problem == UnhandledTypeProblem.HandlerNotFound ? row.HandlerType : row.Type);

    private static string Describe(UnhandledJobTypeFinding finding) =>
        finding.Problem switch
        {
            UnhandledTypeProblem.TypeNotFound => $"{finding.Name} ({finding.Jobs} jobs, type not found)",
            UnhandledTypeProblem.NoHandler => $"{finding.Name} ({finding.Jobs} jobs, no handler registered)",
            _ => $"{finding.Name} ({finding.Jobs} jobs, handler class not found)",
        };

    // The worker's own checks (JobAttempt.ExecuteAsync, MessageRouter), made without creating a handler.
    private UnhandledTypeProblem? ProblemOf(StoredJobType row)
    {
        var type = row.Type == null ? null : JobTypes.Resolve(row.Type);
        if (type == null)
        {
            return UnhandledTypeProblem.TypeNotFound;
        }

        if (row.HandlerType != null)
        {
            return JobTypes.ResolveHandler(row.HandlerType) == null ? UnhandledTypeProblem.HandlerNotFound : null;
        }

        // A job's type must be a job and a message's a message (the handler interfaces' constraints).
        var (contract, handler) = row.Kind == JobKind.Message
            ? (typeof(IMessage), typeof(IMessageHandler<>))
            : (typeof(IJob), typeof(IJobHandler<>));
        if (!contract.IsAssignableFrom(type))
        {
            return UnhandledTypeProblem.NoHandler;
        }

        return _services.IsService(handler.MakeGenericType(type)) ? null : UnhandledTypeProblem.NoHandler;
    }

    internal sealed class StoredJobType
    {
        public JobKind Kind { get; init; }

        public string? Type { get; init; }

        public string? HandlerType { get; init; }

        public int Count { get; init; }
    }
}
