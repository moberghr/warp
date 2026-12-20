using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Warp.Core.Entities;

namespace Warp.Core.Data;

/// <summary>One of the job table's partial (filtered) indexes as a model names it (rule 6.15).</summary>
/// <param name="Name">The index's name in the database.</param>
/// <param name="Schema">The job table's schema, or null for the database's default.</param>
/// <param name="Table">The job table's name.</param>
/// <param name="Columns">The indexed columns, in order, as the model names them.</param>
/// <param name="Filter">The index filter, SQL naming the columns as the model names them.</param>
/// <param name="IsUnique">Whether the index is unique.</param>
public sealed record WarpJobIndex(string Name, string? Schema, string Table, IReadOnlyList<string> Columns, string Filter, bool IsUnique)
{
    /// <summary>
    /// The columns Warp's definition of the index carries beside its key on SQL Server (<c>INCLUDE</c>), as the model
    /// names them; empty when it carries none. They come from Warp's own definition, not from the model's annotations,
    /// so a runtime model (which drops SQL Server's <c>INCLUDE</c> annotation) gives them as well as a migration's
    /// target model. Only the SQL Server helper builds them: PostgreSQL's job indexes carry no included columns
    /// (rule 6.15), and its helper ignores them.
    /// </summary>
    public IReadOnlyList<string> IncludedColumns { get; init; } = [];
}

/// <summary>
/// The job table's partial indexes (rule 6.15), read from a model: the application's, or a migration's
/// <c>TargetModel</c>, which is how the provider packages' online index helpers learn the names, columns and
/// filters of the host's schema and naming convention without a hard-coded string.
/// </summary>
public static class WarpJobIndexes
{
    // SQL Server's INCLUDE annotation, by name: Core references no provider. PostgreSQL and SQLite ignore it.
    internal const string SqlServerIncludeAnnotation = "SqlServer:Include";

    // What the parent index (ParentJobId, CurrentState) carries beside its key on SQL Server. The one source: the model
    // configuration sets it as the annotation, and FindPartial reads it from here, never back from a model.
    internal static readonly string[] ParentIndexIncluded = [nameof(Job.Kind)];

    // The property lists of the job table's partial indexes; WarpPartialIndexes sets their filters.
    internal static readonly string[][] PartialIndexProperties =
    [
        [nameof(Job.Kind), nameof(Job.CurrentState), nameof(Job.Queue), nameof(Job.ScheduleTime)],
        [nameof(Job.CurrentState), nameof(Job.ScheduleTime)],
        [nameof(Job.ParentJobId), nameof(Job.CurrentState)],
        [nameof(Job.ExpireAt)],
    ];

    // The properties each of those indexes carries beside its key on SQL Server, in the same order.
    private static readonly string[][] PartialIndexIncluded = [[], [], ParentIndexIncluded, []];

    /// <summary>
    /// The job table's partial indexes in <paramref name="model"/> that carry a filter. Looked up by entity
    /// NAME, so a migration's target model (built from its snapshot, where entity types are named rather
    /// than bound to CLR types) works as well as the runtime model. Names, columns and filters come from the
    /// model; the included columns come from Warp's own definition, resolved to the model's column names, so
    /// either model gives them. An index a host removed is left out.
    /// </summary>
    public static IReadOnlyList<WarpJobIndex> FindPartial(IReadOnlyModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var job = model.FindEntityType(typeof(Job).FullName!)
            ?? throw new InvalidOperationException($"The model has no {typeof(Job).FullName} entity: is ApplyWarpModel (AddWarp) part of it?");
        var table = job.GetTableName()
            ?? throw new InvalidOperationException($"{typeof(Job).FullName} has no table name in the model.");
        var schema = job.GetSchema();

        return
        [
            .. PartialIndexProperties
            .Zip(PartialIndexIncluded, (x, y) => (Index: FindIndex(job, x), Included: y))
            .Where(x => x.Index is not null)
            .Select(x => (Index: x.Index!, x.Included))
            .Where(x => !string.IsNullOrEmpty(x.Index.GetFilter()))
            .Select(x =>
                new WarpJobIndex(
                    x.Index.GetDatabaseName() ?? throw new InvalidOperationException("A job table index has no name in the model."),
                    schema,
                    table,
#if NET11_0_OR_GREATER
                    // EF Core 11 types index properties as IReadOnlyPropertyBase (an index can name a complex-type
                    // property). Warp's job indexes are all on scalar columns.
                    [.. x.Index.Properties.Cast<IReadOnlyProperty>().Select(y => y.GetColumnName())],
#else
                    [.. x.Index.Properties.Select(y => y.GetColumnName())],
#endif
                    x.Index.GetFilter()!,
                    x.Index.IsUnique)
                {
                    IncludedColumns = ColumnNames(job, x.Included),
                }),
        ];
    }

    private static IReadOnlyIndex? FindIndex(IReadOnlyEntityType job, string[] properties) =>
        job.GetIndexes().SingleOrDefault(x => x.Properties.Select(y => y.Name).SequenceEqual(properties, StringComparer.Ordinal));

    private static string[] ColumnNames(IReadOnlyEntityType job, string[] properties) =>
    [
        .. properties.Select(x => job.FindProperty(x)?.GetColumnName()
            ?? throw new InvalidOperationException($"A job table index includes {x}, which the model does not map.")),
    ];
}
