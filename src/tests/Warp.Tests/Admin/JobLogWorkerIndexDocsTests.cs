using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Admin;

/// <summary>
/// The optional job log worker index of <c>operations/optional-indexes.md</c>, run as the page prints it for each
/// database: afterwards the worker page's read of the job log uses it. The index is not in Warp's model (every job writes
/// to it, rule 6.15), so nothing else creates it; this class has a database of its own, so the index touches no other test.
/// </summary>
[GenerateDatabaseTests]
public abstract class JobLogWorkerIndexDocsTestsBase : IAsyncLifetime
{
    private static readonly DateTime Noon = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;

    protected JobLogWorkerIndexDocsTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task DocumentedStatement_WorkerPageRead_UsesTheIndex()
    {
        // Arrange: the page's rows, a row of another worker and one without a worker beside them.
        var workerId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        await using (var seed = _fixture.CreateContext())
        {
            seed.Set<JobLog>().AddRange(
                Log(jobId, workerId, Noon),
                Log(jobId, workerId, Noon.AddSeconds(1)),
                Log(jobId, Guid.NewGuid(), Noon),
                Log(jobId, null, Noon));
            await seed.SaveChangesAsync(Ct);
        }

        await using (var ctx = _fixture.CreateContext())
        {
            await ctx.Database.ExecuteSqlRawAsync(DocumentedStatement(TestDatabase.KindOf(ctx)), Ct);
        }

        // Act
        PagedSlice<WorkerJobLogModel>? page = null;
        var recorder = await QueryPlans.ObserveAsync(_fixture, async ctx => page = await new DashboardStatsService<TestContext>(ctx, TimeProvider.System).GetWorkerJobLogs(workerId, new BaseListRequest { Page = 0, PageSize = 20 }));

        // Assert: the rows, and a plan that reads the documented index (on PostgreSQL with a sequential scan priced out,
        // so a few rows show the index CAN serve the read).
        page.ShouldNotBeNull();
        page.Items.Count.ShouldBe(2);
        var read = recorder.Statements.First(x => x.Sql.Contains("WHERE", StringComparison.OrdinalIgnoreCase));
        var (plan, provider) = await QueryPlans.PlanAsync(_fixture, read, withoutSequentialScan: true);
        plan.ShouldContain(provider == PlanProvider.PostgreSql ? "ix_job_log_worker_id_timestamp" : "IX_JobLog_WorkerId_Timestamp", Case.Sensitive, read.Sql);
    }

    private static string DocumentedStatement(TestDatabaseKind kind)
    {
        var heading = kind switch
        {
            TestDatabaseKind.PostgreSql => "-- PostgreSQL: job log worker index",
            TestDatabaseKind.SqlServer => "-- SQL Server: job log worker index",
            _ => "-- SQLite: job log worker index",
        };

        return OptionalIndexesPage.Statement(heading);
    }

    private static JobLog Log(Guid jobId, Guid? workerId, DateTime at)
    {
        return new JobLog
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            EventType = nameof(State.Processing),
            Timestamp = at,
            Level = "Information",
            WorkerId = workerId,
        };
    }
}
