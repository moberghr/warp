using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Core;

/// <summary>
/// The indexes the dashboard's large-table reads need, as the database holds them after the schema is created from the
/// model: the job log's worker index is partial (rows with a worker only), the parent index carries Kind beside its
/// key on PostgreSQL and SQL Server (SQLite has no INCLUDE: there the parent index is its key columns), and the listing
/// index ends in Id on every database.
/// </summary>
[GenerateDatabaseTests]
public abstract class DashboardIndexDefinitionTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected DashboardIndexDefinitionTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task JobLogWorkerIndex_CreatedFromTheModel_HoldsOnlyRowsWithAWorker()
    {
        await using var ctx = _fixture.CreateContext();
        var log = ctx.Model.FindEntityType(typeof(JobLog))!;
        var index = Index(log, nameof(JobLog.WorkerId), nameof(JobLog.Timestamp));

        var definition = await DefinitionAsync(ctx, log, index.GetDatabaseName()!);

        definition.Keys.ShouldBe([Column(log, nameof(JobLog.WorkerId)), Column(log, nameof(JobLog.Timestamp))]);
        definition.Included.ShouldBeEmpty();
        definition.Filter.ShouldNotBeNull();
        Normalize(definition.Filter).ShouldBe(Normalize($"{Column(log, nameof(JobLog.WorkerId))} IS NOT NULL"));
    }

    [TimedFact]
    public async Task JobParentIndex_CreatedFromTheModel_CarriesKindWhereTheDatabaseCanInclude()
    {
        await using var ctx = _fixture.CreateContext();
        var job = ctx.Model.FindEntityType(typeof(Job))!;
        var index = Index(job, nameof(Job.ParentJobId), nameof(Job.CurrentState));

        var definition = await DefinitionAsync(ctx, job, index.GetDatabaseName()!);

        definition.Keys.ShouldBe([Column(job, nameof(Job.ParentJobId)), Column(job, nameof(Job.CurrentState))]);
        definition.Included.ShouldBe(ctx.Database.IsSqlite() ? [] : [Column(job, nameof(Job.Kind))]);
        definition.Filter.ShouldNotBeNull();
        Normalize(definition.Filter).ShouldBe(Normalize($"{Column(job, nameof(Job.ParentJobId))} IS NOT NULL"));
    }

    [TimedFact]
    public async Task JobListingIndex_CreatedFromTheModel_EndsInIdAndIsWhole()
    {
        await using var ctx = _fixture.CreateContext();
        var job = ctx.Model.FindEntityType(typeof(Job))!;
        var index = Index(job, nameof(Job.Kind), nameof(Job.CurrentState), nameof(Job.CreateTime), nameof(Job.Id));

        var definition = await DefinitionAsync(ctx, job, index.GetDatabaseName()!);

        definition.Keys.ShouldBe([.. new[] { nameof(Job.Kind), nameof(Job.CurrentState), nameof(Job.CreateTime), nameof(Job.Id) }.Select(x => Column(job, x))]);
        definition.Included.ShouldBeEmpty();
        definition.Filter.ShouldBeNull();
    }

    private static Microsoft.EntityFrameworkCore.Metadata.IIndex Index(Microsoft.EntityFrameworkCore.Metadata.IEntityType entity, params string[] properties)
        => entity.GetIndexes().Single(x => x.Properties.Select(y => y.Name).SequenceEqual(properties, StringComparer.Ordinal));

    private static string Column(Microsoft.EntityFrameworkCore.Metadata.IEntityType entity, string property)
        => entity.FindProperty(property)!.GetColumnName();

    // Quotes, brackets, parentheses and case are how each database prints a predicate, not what it means.
    private static string Normalize(string filter)
        => new([.. filter.Where(x => x is not ('"' or '[' or ']' or '(' or ')' or '`')).Select(char.ToLowerInvariant)]);

    // The index's key columns, included columns and filter, read from the database's catalog.
    private static async Task<(List<string> Keys, List<string> Included, string? Filter)> DefinitionAsync(DbContext ctx, Microsoft.EntityFrameworkCore.Metadata.IEntityType entity, string name)
    {
        var table = entity.GetTableName()!;
        var schema = entity.GetSchema();

        if (ctx.Database.IsSqlServer())
        {
            var columns = await ctx.Database.SqlQuery<SqlServerIndexColumn>(
                $"""
                SELECT c.name AS Name, ic.is_included_column AS Included, ic.key_ordinal AS KeyOrdinal, i.filter_definition AS Filter
                FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.object_id = OBJECT_ID(QUOTENAME({schema}) + N'.' + QUOTENAME({table})) AND i.name = {name}
                """).ToListAsync(Ct);

            return (
                [.. columns.Where(x => !x.Included).OrderBy(x => x.KeyOrdinal).Select(x => x.Name)],
                [.. columns.Where(x => x.Included).Select(x => x.Name)],
                columns.Select(x => x.Filter).FirstOrDefault());
        }

        if (ctx.Database.IsNpgsql())
        {
            var columns = await ctx.Database.SqlQuery<PostgreSqlIndexColumn>(
                $"""
                SELECT a.attname::text AS "Name", k.n > ix.indnkeyatts AS "Included", k.n AS "Position",
                       pg_get_expr(ix.indpred, ix.indrelid) AS "Filter"
                FROM pg_index ix
                JOIN pg_class i ON i.oid = ix.indexrelid
                JOIN pg_namespace s ON s.oid = i.relnamespace
                CROSS JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, n)
                JOIN pg_attribute a ON a.attrelid = ix.indrelid AND a.attnum = k.attnum
                WHERE s.nspname = {schema} AND i.relname = {name}
                """).ToListAsync(Ct);

            return (
                [.. columns.Where(x => !x.Included).OrderBy(x => x.Position).Select(x => x.Name)],
                [.. columns.Where(x => x.Included).OrderBy(x => x.Position).Select(x => x.Name)],
                columns.Select(x => x.Filter).FirstOrDefault());
        }

        var keys = await ctx.Database.SqlQuery<SqliteIndexColumn>($"SELECT name AS Name, seqno AS Position FROM pragma_index_info({name})").ToListAsync(Ct);
        var sql = await ctx.Database.SqlQuery<string>($"SELECT sql AS Value FROM sqlite_master WHERE type = 'index' AND name = {name}").SingleAsync(Ct);
        var where = sql.IndexOf(" WHERE ", StringComparison.OrdinalIgnoreCase);

        return ([.. keys.OrderBy(x => x.Position).Select(x => x.Name)], [], where < 0 ? null : sql[(where + 7)..]);
    }

    private sealed record SqlServerIndexColumn(string Name, bool Included, byte KeyOrdinal, string? Filter);

    private sealed record PostgreSqlIndexColumn(string Name, bool Included, long Position, string? Filter);

    private sealed record SqliteIndexColumn(string Name, long Position);
}
