using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Shouldly;
using Warp.Core.Data;

namespace Warp.Tests.Core;

// The 8.0 migration recreates the job table's four partial indexes (rule 6.15; after 10.1 the parent index carries Kind on SQL Server); EF drops and creates them
// inside the migration's transaction, which locks a large job table for every build. The providers'
// RecreateWarpJobIndexesOnline replaces those lines. Its names, columns and filters come from the model it is handed,
// never from hard-coded names (the included columns are Warp's definition), so these pin what it builds for both namings and for a snapshot-shaped model.
[Trait("Category", "NoDb")]
public class OnlineJobIndexStatementsTests
{
    [Fact]
    public void RecreateWarpJobIndexesOnline_PostgreSql_BuildsEachIndexConcurrentlyOutsideTheTransaction()
    {
        var options = new DbContextOptionsBuilder<TestContext>().UseNpgsql("Host=dummy").UseSnakeCaseNamingConvention().Options;
        using var context = new TestContext(options);
        var migrationBuilder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");

        Warp.Provider.PostgreSql.WarpMigrationBuilderExtensions.RecreateWarpJobIndexesOnline(migrationBuilder, context.Model);

        var operations = migrationBuilder.Operations.Cast<SqlOperation>().ToList();
        operations.Count.ShouldBe(16, "four statements for each of the four indexes");
        operations.ShouldAllBe(x => x.SuppressTransaction);
        operations.Take(4).Select(x => x.Sql).ShouldBe(
        [
            "DROP INDEX CONCURRENTLY IF EXISTS \"warp\".\"ix_job_kind_current_state_queue_schedule_time_warp_new\";",
            "CREATE INDEX CONCURRENTLY \"ix_job_kind_current_state_queue_schedule_time_warp_new\" ON \"warp\".\"job\" (\"kind\", \"current_state\", \"queue\", \"schedule_time\") WHERE \"current_state\" = 1;",
            "DROP INDEX CONCURRENTLY IF EXISTS \"warp\".\"ix_job_kind_current_state_queue_schedule_time\";",
            "ALTER INDEX \"warp\".\"ix_job_kind_current_state_queue_schedule_time_warp_new\" RENAME TO \"ix_job_kind_current_state_queue_schedule_time\";",
        ]);
        operations.ShouldContain(x => x.Sql.Contains("ON \"warp\".\"job\" (\"expire_at\") WHERE \"expire_at\" IS NOT NULL;", StringComparison.Ordinal));
        operations.ShouldContain(x => x.Sql.Contains("ON \"warp\".\"job\" (\"parent_job_id\", \"current_state\") WHERE \"parent_job_id\" IS NOT NULL;", StringComparison.Ordinal));

        // The model carries SQL Server's INCLUDE annotation on every provider; PostgreSQL's indexes include nothing.
        operations.ShouldNotContain(x => x.Sql.Contains("INCLUDE", StringComparison.Ordinal));
    }

    // A migration hands in its TargetModel (design-time); a host may hand in context.Model (runtime), which drops SQL
    // Server's INCLUDE annotation. The parent index carries Kind either way: it is Warp's definition.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecreateWarpJobIndexesOnline_SqlServer_ReplacesEachIndexInPlaceOnlineWhereTheEditionAllows(bool designTimeModel)
    {
        var options = new DbContextOptionsBuilder<TestContext>().UseSqlServer("Server=dummy").Options;
        using var context = new TestContext(options);
        var migrationBuilder = new MigrationBuilder("Microsoft.EntityFrameworkCore.SqlServer");

        Warp.Provider.SqlServer.WarpMigrationBuilderExtensions.RecreateWarpJobIndexesOnline(migrationBuilder, designTimeModel ? DesignTimeModel(context) : context.Model);

        var operations = migrationBuilder.Operations.Cast<SqlOperation>().ToList();
        operations.Count.ShouldBe(4);
        operations.ShouldAllBe(x => x.SuppressTransaction);
        var claim = operations[0].Sql;
        claim.ShouldContain("N'CREATE INDEX [IX_Job_Kind_CurrentState_Queue_ScheduleTime] ON [warp].[Job] ([Kind], [CurrentState], [Queue], [ScheduleTime]) WHERE \"CurrentState\" = 1 WITH (DROP_EXISTING = '");
        claim.ShouldContain("SERVERPROPERTY('EngineEdition')");
        claim.ShouldContain("ONLINE = ");
        operations[2].Sql.ShouldContain("ON [warp].[Job] ([ParentJobId], [CurrentState]) INCLUDE ([Kind]) WHERE \"ParentJobId\" IS NOT NULL");
        operations[3].Sql.ShouldContain("ON [warp].[Job] ([ExpireAt]) WHERE \"ExpireAt\" IS NOT NULL");
    }

    [Fact]
    public void FindPartial_AModelShapedLikeAMigrationSnapshot_ReadsNamesColumnsAndFiltersFromIt()
    {
        // A migration's TargetModel comes from its designer file: entity types named by string, the names,
        // columns and filters as annotations. Nothing here may depend on the CLR type.
        var modelBuilder = new ModelBuilder();
        modelBuilder.Entity("Warp.Core.Entities.Job", x =>
        {
            x.Property<Guid>("Id");
            x.Property<int>("Kind").HasColumnName("k");
            x.Property<int>("CurrentState").HasColumnName("state");
            x.Property<string>("Queue").HasColumnName("q");
            x.Property<DateTime>("ScheduleTime").HasColumnName("due");
            x.HasKey("Id");
            x.HasIndex("Kind", "CurrentState", "Queue", "ScheduleTime").HasDatabaseName("claim_idx").HasFilter("\"state\" = 1");
            x.HasIndex("CurrentState", "ScheduleTime").HasDatabaseName("scheduled_idx");
            x.ToTable("jobs", "ops");
        });

        var indexes = WarpJobIndexes.FindPartial(modelBuilder.FinalizeModel());

        var claim = indexes.ShouldHaveSingleItem("an index without a filter is not one to recreate");
        claim.ShouldBe(new WarpJobIndex("claim_idx", "ops", "jobs", claim.Columns, "\"state\" = 1", IsUnique: false));
        claim.Columns.ShouldBe(["k", "state", "q", "due"]);
        claim.IncludedColumns.ShouldBeEmpty();
    }

    [Fact]
    public void FindPartial_ASnapshotWithoutAnIncludeAnnotation_GivesTheParentIndexWarpsIncludedColumnByItsColumnName()
    {
        // The included columns are Warp's definition, not read from the model: no annotation, Kind still, by the
        // model's column name; an index Warp includes nothing in stays empty.
        var modelBuilder = new ModelBuilder();
        modelBuilder.Entity("Warp.Core.Entities.Job", x =>
        {
            x.Property<Guid>("Id");
            x.Property<int>("Kind").HasColumnName("k");
            x.Property<int>("CurrentState").HasColumnName("state");
            x.Property<Guid?>("ParentJobId").HasColumnName("parent");
            x.Property<DateTime?>("ExpireAt").HasColumnName("expires");
            x.HasKey("Id");
            x.HasIndex("ParentJobId", "CurrentState").HasDatabaseName("parent_idx").HasFilter("\"parent\" IS NOT NULL");
            x.HasIndex("ExpireAt").HasDatabaseName("expiry_idx").HasFilter("\"expires\" IS NOT NULL");
            x.ToTable("jobs", "ops");
        });

        var indexes = WarpJobIndexes.FindPartial(modelBuilder.FinalizeModel());

        indexes.Select(x => (x.Name, string.Join(",", x.IncludedColumns))).ShouldBe([("parent_idx", "k"), ("expiry_idx", string.Empty)]);
    }

    // What a migration's TargetModel is: the design-time model, which keeps design-time annotations.
    private static IModel DesignTimeModel(DbContext context) => context.GetService<IDesignTimeModel>().Model;
}
