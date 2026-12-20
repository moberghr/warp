using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;

namespace Warp.Core.Data;

/// <summary>One of the job table's indexes as a model names it (rule 6.15).</summary>
/// <param name="Name">The index's name in the database.</param>
/// <param name="Schema">The job table's schema, or null for the database's default.</param>
/// <param name="Table">The job table's name.</param>
/// <param name="Columns">The indexed columns, in order, as the model names them.</param>
/// <param name="Filter">The index filter, SQL naming the columns as the model names them; null for a whole index.</param>
/// <param name="IsUnique">Whether the index is unique.</param>
public sealed record WarpJobIndex(string Name, string? Schema, string Table, IReadOnlyList<string> Columns, string? Filter, bool IsUnique)
{
    /// <summary>
    /// The name the index had before Warp added a column to its key, when the model's own naming gives it one: the
    /// listing index was <c>(Kind, CurrentState, CreateTime)</c> up to 10.1 and ends in <c>Id</c> after it, so its default
    /// name changed. Null when the name did not change. The online helpers drop an index of this name once the new one
    /// is built.
    /// </summary>
    public string? PreviousName { get; init; }

    /// <summary>
    /// The columns the index carries beside its key (<c>INCLUDE</c> on PostgreSQL and SQL Server), as the model names
    /// them; empty when it carries none.
    /// </summary>
    public IReadOnlyList<string> IncludedColumns { get; init; } = [];
}

/// <summary>
/// The job table's partial indexes (rule 6.15) and its listing index, read from a model: the application's, or a migration's
/// <c>TargetModel</c>, which is how the provider packages' online index helpers learn the names, columns and
/// filters of the host's schema and naming convention without a hard-coded string.
/// </summary>
public static class WarpJobIndexes
{
    // The providers' INCLUDE annotations, by name: Core references neither provider. Each provider ignores the other's.
    internal const string NpgsqlIncludeAnnotation = "Npgsql:IndexInclude";
    internal const string SqlServerIncludeAnnotation = "SqlServer:Include";

    // What the parent index (ParentJobId, CurrentState) carries beside its key.
    internal static readonly string[] ParentIndexIncluded = [nameof(Job.Kind)];

    // The job log's worker index; WarpPartialIndexes sets its filter (WorkerId IS NOT NULL).
    internal static readonly string[] WorkerLogIndexProperties = [nameof(JobLog.WorkerId), nameof(JobLog.Timestamp)];

    // The dashboard listing index; a whole index. Id was added after 10.1 (its default name changed with it).
    internal static readonly string[] ListingIndexProperties = [nameof(Job.Kind), nameof(Job.CurrentState), nameof(Job.CreateTime), nameof(Job.Id)];

    // The property lists of the job table's partial indexes; WarpPartialIndexes sets their filters.
    internal static readonly string[][] PartialIndexProperties =
    [
        [nameof(Job.Kind), nameof(Job.CurrentState), nameof(Job.Queue), nameof(Job.ScheduleTime)],
        [nameof(Job.CurrentState), nameof(Job.ScheduleTime)],
        [nameof(Job.ParentJobId), nameof(Job.CurrentState)],
        [nameof(Job.ExpireAt)],
    ];

    /// <summary>
    /// The job table's partial indexes in <paramref name="model"/> that carry a filter. Looked up by entity
    /// NAME, so a migration's target model (built from its snapshot, where entity types are named rather
    /// than bound to CLR types) works as well as the runtime model. An index a host removed is left out.
    /// </summary>
    public static IReadOnlyList<WarpJobIndex> FindPartial(IReadOnlyModel model)
    {
        var job = FindJob(model);

        return
        [
            .. PartialIndexProperties
            .Select(x => Find(job, x))
            .OfType<IReadOnlyIndex>()
            .Where(x => !string.IsNullOrEmpty(x.GetFilter()))
            .Select(x => Describe(job, x)),
        ];
    }

    /// <summary>
    /// The job table's indexes Warp has changed since they were first created, which the providers'
    /// <c>RecreateWarpJobIndexesOnline</c> builds again: the partial indexes (<see cref="FindPartial"/>) and the
    /// dashboard listing index <c>(Kind, CurrentState, CreateTime, Id)</c>, whole. Looked up by entity NAME, like
    /// <see cref="FindPartial"/>. An index a host removed is left out.
    /// </summary>
    public static IReadOnlyList<WarpJobIndex> FindRecreatable(IReadOnlyModel model)
    {
        var job = FindJob(model);
        if (Find(job, ListingIndexProperties) is not { } listing)
        {
            return FindPartial(model);
        }

        // The listing index's default name ends in the Id column's since Id joined its key; the same name without that
        // part is the one EF gave it before, under the same naming convention.
        var described = Describe(job, listing);
        var idSuffix = "_" + described.Columns[^1];
        var previous = described.Name.EndsWith(idSuffix, StringComparison.Ordinal) ? described.Name[..^idSuffix.Length] : null;

        return [.. FindPartial(model), described with { PreviousName = previous }];
    }

    private static IReadOnlyEntityType FindJob(IReadOnlyModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        return model.FindEntityType(typeof(Job).FullName!)
            ?? throw new InvalidOperationException($"The model has no {typeof(Job).FullName} entity: is ApplyWarpModel (AddWarp) part of it?");
    }

    private static IReadOnlyIndex? Find(IReadOnlyEntityType job, string[] properties)
        => job.GetIndexes().SingleOrDefault(y => y.Properties.Select(z => z.Name).SequenceEqual(properties, StringComparer.Ordinal));

    private static WarpJobIndex Describe(IReadOnlyEntityType job, IReadOnlyIndex index)
    {
        var table = job.GetTableName()
            ?? throw new InvalidOperationException($"{typeof(Job).FullName} has no table name in the model.");

        return new WarpJobIndex(
            index.GetDatabaseName() ?? throw new InvalidOperationException("A job table index has no name in the model."),
            job.GetSchema(),
            table,
#if NET11_0_OR_GREATER
            // EF Core 11 types index properties as IReadOnlyPropertyBase (an index can name a complex-type
            // property). Warp's job indexes are all on scalar columns.
            [.. index.Properties.Cast<IReadOnlyProperty>().Select(y => y.GetColumnName())],
#else
            [.. index.Properties.Select(y => y.GetColumnName())],
#endif
            index.GetFilter(),
            index.IsUnique)
        {
            IncludedColumns = IncludedColumns(job, index),
        };
    }

    // Both annotations name the same properties (ServiceConfiguration); a model holds whichever its provider kept.
    private static string[] IncludedColumns(IReadOnlyEntityType job, IReadOnlyIndex index)
    {
        if ((index[NpgsqlIncludeAnnotation] ?? index[SqlServerIncludeAnnotation]) is not IEnumerable<string> properties)
        {
            return [];
        }

        return
        [
            .. properties.Select(x => job.FindProperty(x)?.GetColumnName()
                ?? throw new InvalidOperationException($"A job table index includes {x}, which the model does not map.")),
        ];
    }
}
