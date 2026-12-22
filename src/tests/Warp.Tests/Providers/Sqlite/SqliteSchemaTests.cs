using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Provider.Sqlite;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Providers.Sqlite;

// Warp's default configuration (Schema = "warp") works on SQLite. The model keeps the schema; EF Core's SQLite
// provider leaves it out of every statement and migration it generates, and the provider's own SQL names tables by
// their unqualified name. Each raw statement runs here against a database built from a "warp"-schema model, with
// default naming and with snake_case: a schema-qualified name would fail it ("unknown database warp").
[Trait("Category", "Sqlite")]
public sealed class SqliteSchemaTests : IntegrationTestBase, IClassFixture<SqliteClassFixture>
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"schema_{Guid.NewGuid():N}");

    public SqliteSchemaTests(SqliteClassFixture fixture)
        : base(fixture)
    {
    }

    public static TheoryData<bool, string> Statements
    {
        get
        {
            var data = new TheoryData<bool, string>();
            foreach (var snakeCase in new[] { false, true })
            {
                foreach (var member in Members)
                {
                    data.Add(snakeCase, member);
                }
            }

            return data;
        }
    }

    private static string[] Members =>
    [
        "ClaimEnqueuedJobsAsync(one queue)",
        "ClaimEnqueuedJobsAsync(two queues)",
        "ClaimEnqueuedMessagesAsync",
        "LockStaleProcessingJobsAsync",
        "LockJobByIdWaitAsync",
        "LockJobsByIdWaitAsync",
        "LockAllServersAsync",
        "HeartbeatAsync",
        "LockLeaseByServiceNameAsync",
        "LockDefinitionByServiceNameAsync",
        "LockRateLimitBucketByKeyAsync",
        "CompleteJobsAsync",
        "RenewRunningJobsAndReportAsync",
        "ClaimClusterTasksAsync",
        "RequestClusterTaskRunAsync",
        "RenewClusterTaskLeaseAsync",
        "CompleteClusterTaskAsync",
        "RegisterClusterTasksAsync",
    ];

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Directory.CreateDirectory(_directory);
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var file in Directory.EnumerateFiles(_directory, "*.db"))
        {
            SqliteConnection.ClearPool(new SqliteConnection($"Data Source={file}"));
        }

        Directory.Delete(_directory, recursive: true);
        await base.DisposeAsync();
    }

    [TimedTheory]
    [MemberData(nameof(Statements))]
    public async Task ProviderStatement_OnAModelWithTheWarpSchema_FindsItsTablesUnqualified(bool snakeCase, string member)
    {
        await using var context = await CreatedAsync(snakeCase);
        context.Model.FindEntityType(typeof(Job))!.GetSchema().ShouldBe("warp");
        var queries = new SqliteWarpSqlQueries<TestContext>(WarpJobTableNames.FromModel(context.Model));

        await Should.NotThrowAsync(() => Call(queries, context, member));
    }

    // What `dotnet ef migrations add` produces for a "warp"-schema model (an EnsureSchema operation and tables in
    // "warp"), applied to a new file: SQLite's migration SQL leaves the schema out.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteNonQueryAsync_TheMigrationOfAModelWithTheWarpSchema_AppliesWithUnqualifiedTables(bool snakeCase)
    {
        await using var context = new TestContext(Options(snakeCase), schema: "warp");
        var model = context.GetService<IDesignTimeModel>().Model;
        var operations = context.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel());
        operations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.EnsureSchemaOperation>().ShouldContain(x => string.Equals(x.Name, "warp", StringComparison.Ordinal));
        var commands = context.GetService<IMigrationsSqlGenerator>().Generate(operations, model);
        await context.Database.OpenConnectionAsync(Ct);

        await context.GetService<IMigrationCommandExecutor>().ExecuteNonQueryAsync(commands, context.GetService<IRelationalConnection>(), Ct);

        var job = context.Model.FindEntityType(typeof(Job))!.GetTableName()!;
        (await TablesAsync(context)).ShouldContain(job);
    }

    // Warp's configuration as it comes (Schema "warp"), on the fixture's file: the server starts and runs a job.
    [TimedFact]
    public async Task WaitForCompletion_ServerWithWarpsDefaultSchema_RunsAJob()
    {
        await using var server = await WarpTestServer.StartAsync(Fixture);
        server.GetService<IOptions<WarpConfiguration>>().Value.Schema.ShouldBe("warp");
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(Ct);

        await server.WaitForCompletion();

        (await server.GetJob(jobId)).CurrentState.ShouldBe(State.Completed);
    }

    private static async Task<List<string>> TablesAsync(DbContext context)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static Task Call(SqliteWarpSqlQueries<TestContext> queries, TestContext context, string member)
    {
        var serverId = Guid.NewGuid();
        var job = new Job { Id = Guid.NewGuid(), Kind = JobKind.Job, CurrentState = State.Completed, Queue = "default", CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow };
        var owner = new JobRunOwner(job.Id, serverId, serverId, DateTime.UtcNow);

        return member switch
        {
            "ClaimEnqueuedJobsAsync(one queue)" => queries.ClaimEnqueuedJobsAsync(context, ["default"], serverId, DateTime.UtcNow, 10, null, Ct),
            "ClaimEnqueuedJobsAsync(two queues)" => queries.ClaimEnqueuedJobsAsync(context, ["a", "b"], serverId, DateTime.UtcNow, 10, null, Ct),
            "ClaimEnqueuedMessagesAsync" => queries.ClaimEnqueuedMessagesAsync(context, 10, Ct),
            "LockStaleProcessingJobsAsync" => InTransaction(context, () => queries.LockStaleProcessingJobsAsync(context, DateTime.UtcNow, Ct)),
            "LockJobByIdWaitAsync" => InTransaction(context, () => queries.LockJobByIdWaitAsync(context, job.Id, Ct)),
            "LockJobsByIdWaitAsync" => InTransaction(context, () => queries.LockJobsByIdWaitAsync(context, [job.Id], Ct)),
            "LockAllServersAsync" => InTransaction(context, () => queries.LockAllServersAsync(context, Ct)),
            "HeartbeatAsync" => queries.HeartbeatAsync(context, serverId, DateTime.UtcNow, null, null, Ct),
            "LockLeaseByServiceNameAsync" => InTransaction(context, () => queries.LockLeaseByServiceNameAsync(context, "service", Ct)),
            "LockDefinitionByServiceNameAsync" => InTransaction(context, () => queries.LockDefinitionByServiceNameAsync(context, "service", Ct)),
            "LockRateLimitBucketByKeyAsync" => InTransaction(context, () => queries.LockRateLimitBucketByKeyAsync(context, "key", Ct)),
            "CompleteJobsAsync" => queries.CompleteJobsAsync(context, [job], [owner], [new JobLog { Id = Guid.NewGuid(), JobId = job.Id, EventType = "Completed", Timestamp = DateTime.UtcNow }], Ct),
            "RenewRunningJobsAndReportAsync" => queries.RenewRunningJobsAndReportAsync(context, [owner], DateTime.UtcNow, Ct),
            "ClaimClusterTasksAsync" => queries.ClaimClusterTasksAsync(context, ["task"], serverId, TimeSpan.FromSeconds(30), Ct),
            "RequestClusterTaskRunAsync" => queries.RequestClusterTaskRunAsync(context, "task", serverId, Ct),
            "RenewClusterTaskLeaseAsync" => queries.RenewClusterTaskLeaseAsync(context, "task", serverId, Ct),
            "CompleteClusterTaskAsync" => queries.CompleteClusterTaskAsync(context, new ClusterTaskCompletion("task", serverId, DidWork: false, Rerun: false, Record: true, null, null, 1), Ct),
            "RegisterClusterTasksAsync" => queries.RegisterClusterTasksAsync(context, [new ClusterTaskRegistration("task", 5)], Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(member), member, null),
        };
    }

    private static async Task InTransaction(DbContext context, Func<Task> work)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        await work();
    }

    private DbContextOptions<TestContext> Options(bool snakeCase)
    {
        var builder = new DbContextOptionsBuilder<TestContext>()
            .UseSqlite($"Data Source={Path.Combine(_directory, snakeCase ? "snake.db" : "default.db")}");

        // The snake-case shape is this test's own (Uncached()); the default one is the SQLite fixture's.
        return snakeCase ? builder.UseSnakeCaseNamingConvention().Uncached().Options : builder.Options;
    }

    private async Task<TestContext> CreatedAsync(bool snakeCase)
    {
        var context = new TestContext(Options(snakeCase), schema: "warp");
        await context.Database.EnsureCreatedAsync(Ct);

        return context;
    }
}
