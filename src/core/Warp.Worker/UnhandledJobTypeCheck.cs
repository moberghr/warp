using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Warp.Core.Data;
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
/// The read is bounded: for each state a job waits or runs in, the oldest <see cref="RowsPerState"/> rows through the
/// listing index (Kind, CurrentState, CreateTime), never a scan of the table, whose cost would grow with its finished
/// rows. Renamed types are the jobs created before the deploy, so the oldest rows are where they are; a state whose read
/// came back full makes every count it fed a lower bound ("at least"). Jobs are kept when on the queues this server's
/// worker groups drain (in memory: a queue predicate in SQL would read past the bound), so the jobs of another
/// application sharing the database are not reported; unrouted messages on every queue, because the message router
/// claims those from all of them. Each statement runs under <see cref="ReadTimeout"/>; a read that fails or times out
/// gives up with one Debug line and writes nothing, and none takes a lock on SQL Server (read uncommitted, a report).
/// </para>
/// </summary>
internal sealed class UnhandledJobTypeCheck
{
    internal const int RowsPerState = 5_000;

    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    // Every (kind, state) the check reads. A message once routed has handed its work to its children (jobs).
    internal static readonly (JobKind Kind, State State)[] States =
    [
        (JobKind.Job, State.Enqueued),
        (JobKind.Job, State.Scheduled),
        (JobKind.Job, State.Awaiting),
        (JobKind.Job, State.Processing),
        (JobKind.Message, State.Enqueued),
        (JobKind.Message, State.Scheduled),
        (JobKind.Message, State.Awaiting),
    ];

    private readonly IServiceProviderIsService _services;
    private readonly ILogger<UnhandledJobTypeCheck> _logger;
    private readonly int _rowsPerState;

    public UnhandledJobTypeCheck(IServiceProviderIsService services, ILogger<UnhandledJobTypeCheck> logger)
        : this(services, logger, RowsPerState)
    {
    }

    // Tests read with a small bound instead of seeding thousands of rows.
    internal UnhandledJobTypeCheck(IServiceProviderIsService services, ILogger<UnhandledJobTypeCheck> logger, int rowsPerState)
    {
        _services = services;
        _logger = logger;
        _rowsPerState = rowsPerState;
    }

    /// <summary>Checks and stores the report of <paramref name="serverId"/>; null when the read gave up.</summary>
    public async Task<IReadOnlyList<UnhandledJobTypeFinding>?> RunAsync(DbContext context, Guid serverId, IReadOnlyCollection<string> queues, CancellationToken ct)
    {
        List<StoredJobType> stored;
        try
        {
            stored = await ReadAsync(context, queues, _rowsPerState, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Warp did not check the job types of the unfinished jobs: the read failed or took longer than {Timeout}.", ReadTimeout);

            return null;
        }

        // Names that differ only in case are one key on SQL Server: one finding, its counts summed, the first spelling
        // (ordinal order) kept, so the log and the stored report agree and the save does not fail on the key.
        var findings = stored
            .Select(x => (Problem: ProblemOf(x), Row: x))
            .Where(x => x.Problem != null)
            .GroupBy(x => (x.Row.Kind, Problem: x.Problem!.Value, Name: NameOf(x.Problem!.Value, x.Row)))
            .Select(x => new UnhandledJobTypeFinding(x.Key.Problem, x.Key.Name, x.Sum(y => (long)y.Row.Count), x.Any(y => y.Row.AtLeast), x.Key.Kind))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .ThenBy(x => x.Kind)
            .ThenBy(x => x.Problem)
            .GroupBy(x => ServerGaugeKeys.UnhandledType(serverId, x.Problem, x.Name, x.Kind), StoreKeyComparer.For(context))
            .Select(x => x.First() with { Jobs = x.Sum(y => y.Jobs), AtLeast = x.Any(y => y.AtLeast) })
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

    // The oldest rows of one (kind, state), off the listing index: a seek on (Kind, CurrentState) read in CreateTime
    // order, stopping after the limit. The kind and state are literals so each statement has a plan of its own.
    internal static IQueryable<OldestRow> OldestQuery(DbContext context, JobKind kind, State state, int limit) =>
        context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Kind == EF.Constant(kind))
            .InState(state)
            .OrderBy(x => x.CreateTime)
            .Take(limit)
            .Select(x =>
                new OldestRow
                {
                    Id = x.Id,
                    Type = x.Type,
                    HandlerType = x.HandlerType,
                    Queue = x.Queue,
                });

    internal static async Task<List<StoredJobType>> ReadAsync(DbContext context, IReadOnlyCollection<string> queues, int limit, CancellationToken ct)
    {
        var timeout = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(ReadTimeout);

        // SQL Server without read-committed snapshot would make the read wait on every row a worker holds; the report
        // needs no committed read. PostgreSQL never blocks a read (and reads uncommitted as committed); SQLite takes
        // its write lock for any transaction, so it reads without one.
        var transaction = IsSqlServer(context)
            ? await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadUncommitted, ct)
            : null;
        try
        {
            var reads = new List<StateRead>();
            foreach (var (kind, state) in States)
            {
                var rows = await OldestQuery(context, kind, state, limit).ToListAsync(ct);
                reads.Add(new StateRead(kind, rows, rows.Count >= limit));
            }

            return Tally(reads, queues, StoreKeyComparer.For(context));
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

    // A job that changes state between two reads is seen twice: counted once, where it was read first. A count is
    // exact only when EVERY read of its kind came back unfilled: past a full read's bound may lie jobs of any type,
    // also of one that read did not return. Jobs are kept on the drained queues, compared as the claim's queue predicate
    // compares them (case ignored on SQL Server), messages on any queue.
    internal static List<StoredJobType> Tally(IEnumerable<StateRead> reads, IReadOnlyCollection<string> queues, IEqualityComparer<string> queueComparer)
    {
        var drained = queues.ToHashSet(queueComparer);
        var seen = new HashSet<Guid>();
        var bounded = reads
            .Where(x => x.AtLeast)
            .Select(x => x.Kind)
            .ToHashSet();
        var observed = reads
            .SelectMany(read => read.Rows
                .Where(x => read.Kind == JobKind.Message || drained.Contains(x.Queue))
                .Select(x => (read.Kind, Row: x, First: seen.Add(x.Id))))
            .ToList();

        return [.. observed
            .GroupBy(x => (x.Kind, x.Row.Type, x.Row.HandlerType))
            .Where(x => x.Any(y => y.First))
            .Select(x =>
                new StoredJobType
                {
                    Kind = x.Key.Kind,
                    Type = x.Key.Type,
                    HandlerType = x.Key.HandlerType,
                    Count = x.Count(y => y.First),
                    AtLeast = bounded.Contains(x.Key.Kind),
                }),
        ];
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
                    Key = ServerGaugeKeys.UnhandledType(serverId, x.Problem, x.Name, x.Kind),
                    Value = ServerGaugeKeys.UnhandledJobs(x.Jobs, x.AtLeast),
                });
        context.Set<Statistic>().AddRange(rows);
        await context.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        context.ChangeTracker.Clear();
    }

    private static string Jobs(UnhandledJobTypeFinding finding) =>
        finding.AtLeast ? $"at least {finding.Jobs} jobs" : $"{finding.Jobs} jobs";

    private static bool IsSqlServer(DbContext context) =>
        context.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true;

    private static string NameOf(UnhandledTypeProblem problem, StoredJobType row) =>
        WarpTelemetry.GetShortTypeName(problem == UnhandledTypeProblem.HandlerNotFound ? row.HandlerType : row.Type);

    private static string Describe(UnhandledJobTypeFinding finding) =>
        finding.Problem switch
        {
            UnhandledTypeProblem.TypeNotFound => $"{finding.Name} ({Jobs(finding)}, type not found)",
            UnhandledTypeProblem.NoHandler => $"{finding.Name} ({Jobs(finding)}, no handler registered)",
            _ => $"{finding.Name} ({Jobs(finding)}, handler class not found)",
        };

    // The worker's own checks (JobAttempt.ExecuteAsync, MessageRouter), made without creating a handler.
    private UnhandledTypeProblem? ProblemOf(StoredJobType row)
    {
        var type = row.Type == null ? null : TryLoad(row.Type, JobTypes.Resolve);
        if (type == null)
        {
            return UnhandledTypeProblem.TypeNotFound;
        }

        if (row.HandlerType != null)
        {
            return TryLoad(row.HandlerType, JobTypes.ResolveHandler) == null ? UnhandledTypeProblem.HandlerNotFound : null;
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

    // Type.GetType returns null for a type that is not there, but throws for a name it cannot load (an assembly
    // version it cannot parse or bind, a broken assembly). The worker cannot run such a job either: it is not found,
    // and the rest of the report goes on.
    private static Type? TryLoad(string name, Func<string, Type?> resolve)
    {
        try
        {
            return resolve(name);
        }
        catch (Exception ex) when (ex is FileLoadException or FileNotFoundException or BadImageFormatException or TypeLoadException or ArgumentException or System.Reflection.TargetInvocationException)
        {
            return null;
        }
    }

    internal sealed class StoredJobType
    {
        public JobKind Kind { get; init; }

        public string? Type { get; init; }

        public string? HandlerType { get; init; }

        public int Count { get; init; }

        // The state it was read from hit the row limit: more jobs of the type may wait beyond it.
        public bool AtLeast { get; init; }
    }

    internal sealed record StateRead(JobKind Kind, IReadOnlyList<OldestRow> Rows, bool AtLeast);

    internal sealed class OldestRow
    {
        public Guid Id { get; init; }

        public string? Type { get; init; }

        public string? HandlerType { get; init; }

        public string Queue { get; init; } = string.Empty;
    }
}
