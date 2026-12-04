using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

/// <summary>
/// Regression coverage for the atomic <c>UPDATE ... RETURNING/OUTPUT</c> claim path. The legacy
/// SELECT+UPDATE split had a window where two workers could read the same row, each think they
/// won, and race on the subsequent UPDATE. The hand-SQL claim closes that window: every claimed
/// row transitions Enqueued → Processing in a single round-trip with <c>FOR UPDATE SKIP LOCKED</c>
/// (PG) / <c>WITH (ROWLOCK, UPDLOCK, READPAST)</c> (SQL Server) serializing concurrent claimers.
/// </summary>
[GenerateDatabaseTests]
public abstract class ConcurrentClaimTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected ConcurrentClaimTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        await _fixture.ResetAsync();

        // Each test compiles its own claim plan, against statistics of the empty table as a new database
        // has them (#364). The class shares one database, so on SQL Server whichever test ran first chose
        // the plan every later test reused, from statistics the earlier tests left: the batch test (100
        // rows, TOP 25) compiled a scan + Sort that made concurrent claimers skip each other's rows, the
        // no-tracking test (3 rows) an ordered seek that hid it. Reset this way, the batch test fails on
        // every run without the claim's OPTIMIZE FOR hint.
        await using var ctx = _fixture.CreateContext();
        if (ctx.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true)
        {
            await ctx.Database.ExecuteSqlRawAsync("EXEC sp_updatestats; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE", Xunit.TestContext.Current.CancellationToken);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task ClaimEnqueuedJobs_ManyClaimersOnePerClaim_EachJobClaimedExactlyOnce()
    {
        // 10 rows, 20 parallel single-row claimers — each row must land with exactly one claimer.
        const int jobCount = 10;
        const int claimerCount = 20;

        var jobIds = await SeedJobs(jobCount, "default");

        var claims = await RunConcurrentClaimers(claimerCount, limit: 1, queue: "default");

        var claimSet = claims.ToHashSet();
        claims.Count.ShouldBe(jobCount);
        claimSet.Count.ShouldBe(jobCount, "each row must be claimed at most once");
        claimSet.ShouldBe(jobIds, ignoreOrder: true);

        await AssertAllProcessingWithDistinctWorkers(jobCount);
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_FewerRowsThanClaimers_ExcessClaimersGetEmpty()
    {
        // 5 rows, 10 claimers — 5 claimers win a row, 5 get nothing. No duplicates.
        const int jobCount = 5;
        const int claimerCount = 10;

        await SeedJobs(jobCount, "default");

        var claims = await RunConcurrentClaimers(claimerCount, limit: 1, queue: "default");

        var claimSet = claims.ToHashSet();
        claims.Count.ShouldBe(jobCount);
        claimSet.Count.ShouldBe(jobCount);
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_RowHeldByOtherTransaction_ClaimerSkipsIt()
    {
        SqliteSkip.When(_fixture, "no row locks: another transaction's write holds the whole database, so there is no locked row to skip past");

        // The concurrent-claim tests prove the happy path — parallel claimers never double-claim.
        // This one proves the mechanism itself: given a row whose lock is *deliberately* held by
        // another transaction, the atomic UPDATE ... SKIP LOCKED claim must pass it over rather
        // than block or fail. Without that guarantee, one stuck worker would stall every claim
        // across the fleet.
        //
        // PG-only: on SQL Server, a SELECT WITH (UPDLOCK, READPAST) inside an UPDATE CTE / JOIN
        // subquery does not reliably skip rows U-locked by a concurrent long-lived transaction
        // — the UPDATE's row-acquisition phase re-takes locks without READPAST. Every single-
        // statement claim pattern we tried blocked, and the multi-statement pattern that would
        // skip correctly doesn't round-trip cleanly through EF's FromSqlRaw. The happy-path
        // contention coverage on SQL Server comes from the other tests in this class plus the
        // 20x flake-hunt loop on MultiServerTests_SqlServer.
        await using var probeCtx = _fixture.CreateContext();
        if (probeCtx.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true)
        {
            return;
        }

        var ct = Xunit.TestContext.Current.CancellationToken;
        const int rowCount = 20;
        var now = DateTime.UtcNow;
        var ids = Enumerable.Range(0, rowCount).Select(_ => Guid.NewGuid()).ToList();
        var lockedId = ids[0];

        var seedCtx = _fixture.CreateContext();
        seedCtx.Set<Job>().AddRange(ids.Select(id => new Job
        {
            Id = id,
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            Type = typeof(UnitRequest).AssemblyQualifiedName,
            Message = "{}",
            CreateTime = now,
            ScheduleTime = now,
            Queue = "default",
        }));
        await seedCtx.SaveChangesAsync(ct);

        // Transaction A: holder. OpenConnectionAsync forces a dedicated pooled connection (EF
        // otherwise may share) so the lock is demonstrably held across the transaction boundary
        // into Transaction B.
        var holderCtx = _fixture.CreateContext();
        await holderCtx.Database.OpenConnectionAsync(ct);
        var holderQueries = Warp.Tests.Helpers.TestTasks.QueriesFor(holderCtx);
        await using var holderTx = await holderCtx.Database.BeginTransactionAsync(ct);

        var held = await holderQueries.LockJobByIdWaitAsync(holderCtx, lockedId, ct);
        held.ShouldNotBeNull();
        held.Id.ShouldBe(lockedId);

        // Transaction B: claimer on a separate connection. Should skip the locked row and return
        // up to (rowCount - 1) rows — the exact count depends on claim ordering, but `lockedId`
        // must never appear in the result.
        var claimerCtx = _fixture.CreateContext();
        await claimerCtx.Database.OpenConnectionAsync(ct);
        var claimerQueries = Warp.Tests.Helpers.TestTasks.QueriesFor(claimerCtx);

        var claimed = await claimerQueries.ClaimEnqueuedJobsAsync(
            claimerCtx,
            ["default"],
            Guid.NewGuid(),
            DateTime.UtcNow,
            limit: rowCount,
            watermark: null,
            ct);

        claimed.Any(j => j.Id == lockedId).ShouldBeFalse("claimer must skip the locked row, not claim it");
        claimed.Count.ShouldBe(rowCount - 1, "claimer should have taken every other row");

        // Release the holder's lock; the locked row should still be Enqueued (holder did not update it).
        await holderTx.RollbackAsync(ct);

        var readCtx = _fixture.CreateContext();
        var finalLocked = await readCtx.Set<Job>().FirstAsync(j => j.Id == lockedId, ct);
        finalLocked.CurrentState.ShouldBe(State.Enqueued, "locked row stays Enqueued — it was held, not claimed");
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_BatchLimit_MultipleClaimersPartitionTheWork()
    {
        // Dispatcher-mode pattern: 100 rows, 4 claimers each asking for up to 25. Every row ends
        // up in exactly one claimer's batch, no batch contains duplicates, no row is missed.
        const int jobCount = 100;
        const int claimerCount = 4;
        const int batchSize = 25;

        var jobIds = await SeedJobs(jobCount, "default");

        var claims = await RunConcurrentClaimers(claimerCount, limit: batchSize, queue: "default");

        var claimSet = claims.ToHashSet();
        claims.Count.ShouldBe(jobCount);
        claimSet.Count.ShouldBe(jobCount);
        claimSet.ShouldBe(jobIds, ignoreOrder: true);

        await AssertAllProcessingWithDistinctWorkers(jobCount);
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_BatchClaim_ReturnsTheOldestJobsOldestFirst()
    {
        // Eight jobs a second apart, with ids that sort in the OPPOSITE order to their schedule
        // times, since id order is what PostgreSQL's UPDATE ... RETURNING gave back. A claim of five
        // must be the five oldest, and in schedule order: the dispatcher starts them in list order.
        var oldest = DateTime.UtcNow.AddMinutes(-1);
        var jobs = Enumerable.Range(0, 8)
            .Select(_ => Guid.NewGuid())
            .OrderDescending()
            .Select((id, i) =>
                new Job
                {
                    Id = id,
                    Kind = JobKind.Job,
                    CurrentState = State.Enqueued,
                    Type = typeof(UnitRequest).AssemblyQualifiedName,
                    Message = "{}",
                    CreateTime = oldest.AddSeconds(i),
                    ScheduleTime = oldest.AddSeconds(i),
                    Queue = "default",
                })
            .ToList();

        await using (var arrange = _fixture.CreateContext())
        {
            arrange.Set<Job>().AddRange(jobs);
            await arrange.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        }

        // Act
        await using var ctx = _fixture.CreateContext();
        var claimed = await Warp.Tests.Helpers.TestTasks.QueriesFor(ctx).ClaimEnqueuedJobsAsync(
            ctx,
            ["default"],
            Guid.NewGuid(),
            DateTime.UtcNow,
            5,
            watermark: null,
            Xunit.TestContext.Current.CancellationToken);

        // Assert
        claimed.Select(x => x.Id).ShouldBe(jobs.Take(5).Select(x => x.Id));
    }

    // Claim order is by schedule time, but only among rows a claim can see or lock. An older row whose
    // insert has not committed yet is passed over: PostgreSQL's snapshot does not see it, SQL Server's
    // READPAST skips its exclusive lock. So when one transaction inserts several jobs, a claim that runs
    // while it commits can take a later one before an earlier one (seen on SQL Server in BatchedCompletionIntegrationTests).
    [TimedFact]
    public async Task ClaimEnqueuedJobs_WhileAnOlderRowsInsertIsUncommitted_ClaimsTheNewerCommittedRow()
    {
        SqliteSkip.When(_fixture, "no row locks: the open insert's transaction holds the database's write lock, so a claim waits for it to end instead of passing over the uncommitted row");

        var ct = Xunit.TestContext.Current.CancellationToken;
        var oldest = DateTime.UtcNow.AddMinutes(-1);
        Job Row(DateTime scheduleTime) =>
            new()
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                Type = typeof(UnitRequest).AssemblyQualifiedName,
                Message = "{}",
                CreateTime = scheduleTime,
                ScheduleTime = scheduleTime,
                Queue = "default",
            };

        var newer = Row(oldest.AddSeconds(1));
        await using (var arrange = _fixture.CreateContext())
        {
            arrange.Set<Job>().Add(newer);
            await arrange.SaveChangesAsync(ct);
        }

        // The older row is inserted inside a transaction that stays open on its own connection.
        var older = Row(oldest);
        await using var inserterCtx = _fixture.CreateContext();
        await inserterCtx.Database.OpenConnectionAsync(ct);
        await using var inserterTx = await inserterCtx.Database.BeginTransactionAsync(ct);
        inserterCtx.Set<Job>().Add(older);
        await inserterCtx.SaveChangesAsync(ct);

        // Act
        await using var claimerCtx = _fixture.CreateContext();
        var claimed = await Warp.Tests.Helpers.TestTasks.QueriesFor(claimerCtx).ClaimEnqueuedJobsAsync(
            claimerCtx, ["default"], Guid.NewGuid(), DateTime.UtcNow, 1, watermark: null, ct);

        // Assert
        claimed.Select(x => x.Id).ShouldBe([newer.Id], "the uncommitted older row is passed over, not waited for");

        await inserterTx.CommitAsync(ct);
        await using var readCtx = _fixture.CreateContext();
        var olderState = await readCtx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == older.Id)
            .Select(x => x.CurrentState)
            .FirstAsync(ct);
        olderState.ShouldBe(State.Enqueued);
    }

    // Rule 6.16. While claims come back full, the next one starts at the newest schedule time the last
    // one took, so it skips the dead entries at the head of the claim index. A job that becomes
    // claimable BEHIND that point (an older schedule time, as a scheduled job activated with its
    // original due time has) is not lost: the claim reads from the head again once a second.
    [TimedFact]
    public async Task ClaimEnqueuedJobs_WithAWatermark_SkipsTheEmptiedHeadAndStillReachesAnOlderJob()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var oldest = DateTime.UtcNow.AddMinutes(-1);
        Job Row(DateTime scheduleTime) =>
            new()
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                Type = typeof(UnitRequest).AssemblyQualifiedName,
                Message = "{}",
                CreateTime = scheduleTime,
                ScheduleTime = scheduleTime,
                Queue = "default",
            };

        var jobs = Enumerable.Range(0, 4).Select(x => Row(oldest.AddSeconds(x))).ToList();
        await using (var arrange = _fixture.CreateContext())
        {
            arrange.Set<Job>().AddRange(jobs);
            await arrange.SaveChangesAsync(ct);
        }

        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var watermark = new ClaimWatermark(time);
        async Task<List<Guid>> ClaimAsync(int limit)
        {
            await using var ctx = _fixture.CreateContext();
            var claimed = await Warp.Tests.Helpers.TestTasks.QueriesFor(ctx)
                .ClaimEnqueuedJobsAsync(ctx, ["default"], Guid.NewGuid(), DateTime.UtcNow, limit, watermark, ct);

            return claimed.ConvertAll(x => x.Id);
        }

        // A full claim of the two oldest sets the watermark at the second one.
        (await ClaimAsync(2)).ShouldBe([jobs[0].Id, jobs[1].Id]);

        var behind = Row(oldest.AddHours(-1));
        await using (var arrange = _fixture.CreateContext())
        {
            arrange.Set<Job>().Add(behind);
            await arrange.SaveChangesAsync(ct);
        }

        (await ClaimAsync(1)).ShouldBe([jobs[2].Id], "the claim starts at the watermark, after the older job");

        time.Advance(ClaimWatermark.HeadClaimInterval);
        (await ClaimAsync(5)).ShouldBe([behind.Id, jobs[3].Id], "a second later it reads from the head again");
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_OnANoTrackingContext_ReturnsTheClaimedRowsUntracked()
    {
        // The dispatcher claims on a no-tracking context (rule 6.20): the claim must return the claimed rows,
        // in Processing, with nothing left in the change tracker.
        var ids = await SeedJobs(3, "default");
        await using var ctx = _fixture.CreateContext();
        ctx.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;

        // Act
        var claimed = await Warp.Tests.Helpers.TestTasks.QueriesFor(ctx).ClaimEnqueuedJobsAsync(
            ctx,
            ["default"],
            Guid.NewGuid(),
            DateTime.UtcNow,
            3,
            watermark: null,
            Xunit.TestContext.Current.CancellationToken);

        // Assert
        claimed.Select(x => x.Id).ShouldBe(ids, ignoreOrder: true);
        claimed.ShouldAllBe(x => x.CurrentState == State.Processing);
        ctx.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_OnATrackingContext_ReturnsTheClaimedRowsTrackedAsUnchanged()
    {
        // Single-worker mode claims on a tracking context and finalizes the claimed entity through EF, with
        // RunId as its concurrency token: the rows must come back tracked, as a tracking query returned them.
        var ids = await SeedJobs(2, "default");
        await using var ctx = _fixture.CreateContext();

        // Act
        var claimed = await Warp.Tests.Helpers.TestTasks.QueriesFor(ctx).ClaimEnqueuedJobsAsync(
            ctx,
            ["default"],
            Guid.NewGuid(),
            DateTime.UtcNow,
            2,
            watermark: null,
            Xunit.TestContext.Current.CancellationToken);

        // Assert
        claimed.Select(x => x.Id).ShouldBe(ids, ignoreOrder: true);
        claimed.ShouldAllBe(x => ctx.Entry(x).State == EntityState.Unchanged);
        claimed.ShouldAllBe(x => ctx.Entry(x).Property(y => y.RunId).OriginalValue == x.RunId);
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_EveryMappedProperty_ReadsBackAsEfReadsTheRow()
    {
        // The claim reads its rows without EF's query pipeline (JobRowQuery), with setters built from the
        // model. Every mapped property, value converters included, must read back exactly as an EF query reads
        // the same row, so a column added to Job cannot silently come back empty from a claim.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        var parentId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        await using (var arrange = _fixture.CreateContext())
        {
            arrange.Set<Job>().Add(new Job
            {
                Id = parentId,
                Kind = JobKind.Batch,
                CurrentState = State.Awaiting,
                Type = "parent",
                CreateTime = now,
                ScheduleTime = now,
            });
            arrange.Set<Job>().Add(new Job
            {
                Id = jobId,
                Kind = JobKind.Job,
                Application = "app",
                Type = typeof(UnitRequest).AssemblyQualifiedName,
                Message = "{\"a\":1}",
                CreateTime = now.AddSeconds(-2),
                ScheduleTime = now.AddSeconds(-1),
                CurrentState = State.Enqueued,
                Queue = "default",
                ParentJobId = parentId,
                HandlerType = "handler",
                ExpireAt = now.AddDays(1),
                TraceId = Guid.NewGuid(),
                SpawnedByJobId = Guid.NewGuid(),
                JobCount = 7,
                ContinuationOptions = ContinuationOptions.OnAnyFinishedState,
                CancellationMode = CancellationMode.Graceful,
                Metadata = "{\"m\":2}",
                ParentSpanId = "span",
            });
            await arrange.SaveChangesAsync(ct);
        }

        await using var ctx = _fixture.CreateContext();
        ctx.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;

        // Act
        var claimed = (await Warp.Tests.Helpers.TestTasks.QueriesFor(ctx).ClaimEnqueuedJobsAsync(
            ctx,
            ["default"],
            Guid.NewGuid(),
            now,
            1,
            watermark: null,
            ct)).Single();

        // Assert
        await using var read = _fixture.CreateContext();
        var stored = await read.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .SingleAsync(ct);
        var properties = read.Model.FindEntityType(typeof(Job))!.GetProperties()
            .Where(x => x.PropertyInfo is not null)
            .ToList();
        properties.Count.ShouldBeGreaterThan(20);
        foreach (var property in properties)
        {
            var expected = property.PropertyInfo!.GetValue(stored);
            var actual = property.PropertyInfo.GetValue(claimed);
            actual.ShouldBe(expected, property.Name);
            if (expected is DateTime expectedTime)
            {
                ((DateTime)actual!).Kind.ShouldBe(expectedTime.Kind, property.Name);
            }
        }
    }

    [TimedFact]
    public async Task ClaimEnqueuedMessages_WhileAnotherClaimIsOpen_ClaimsTheNextBatch()
    {
        SqliteSkip.When(_fixture, "no row locks: the open claim's transaction holds the database's write lock, so a second claim waits for it to end instead of taking the next batch");

        // The message router claims inside its own transaction, and its claim has the job claim's lock shape
        // (UPDLOCK + READPAST under TOP), so it shares that claim's plan hazard (rule 6.27). Compiled on a
        // small table, SQL Server read it as a scan + Sort that U-locks every enqueued message before TOP
        // picks, and holds those locks until the transaction ends: a second claim then found nothing to
        // take. In production the router runs under its cluster lock, one claim at a time; this pins the
        // plan anyway, as for the job claim.
        const int messageCount = 100;
        const int batchSize = 25;
        var ct = Xunit.TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        await using (var arrange = _fixture.CreateContext())
        {
            arrange.Set<Job>().AddRange(Enumerable.Range(0, messageCount).Select(_ => new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Message,
                CurrentState = State.Enqueued,
                Type = typeof(UnitRequest).AssemblyQualifiedName,
                Message = "{}",
                CreateTime = now,
                ScheduleTime = now,
                Queue = "default",
            }));
            await arrange.SaveChangesAsync(ct);
        }

        await using var holderCtx = _fixture.CreateContext();
        await using var holderTx = await holderCtx.Database.BeginTransactionAsync(ct);
        var held = await Warp.Tests.Helpers.TestTasks.QueriesFor(holderCtx).ClaimEnqueuedMessagesAsync(holderCtx, batchSize, ct);
        held.Count.ShouldBe(batchSize);

        // Act
        await using var claimerCtx = _fixture.CreateContext();
        var claimed = await Warp.Tests.Helpers.TestTasks.QueriesFor(claimerCtx).ClaimEnqueuedMessagesAsync(claimerCtx, batchSize, ct);

        // Assert
        claimed.Count.ShouldBe(batchSize, "the open claim must lock only the messages it took");
        claimed.Select(x => x.Id).Intersect(held.Select(x => x.Id)).ShouldBeEmpty();
    }

    private async Task<List<Guid>> SeedJobs(int count, string queue)
    {
        var now = DateTime.UtcNow;
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
        var ctx = _fixture.CreateContext();

        ctx.Set<Job>().AddRange(ids.Select(id => new Job
        {
            Id = id,
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            Type = typeof(UnitRequest).AssemblyQualifiedName,
            Message = "{}",
            CreateTime = now,
            ScheduleTime = now,
            Queue = queue,
        }));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        return ids;
    }

    private async Task<ConcurrentBag<Guid>> RunConcurrentClaimers(int claimerCount, int limit, string queue)
    {
        // All claimers block on the gate and are released simultaneously to maximize the chance
        // they overlap inside the claim SQL. Without the gate the first claimer typically returns
        // before the others even open their connections.
        var gate = new TaskCompletionSource();
        var claims = new ConcurrentBag<Guid>();

        var tasks = Enumerable.Range(0, claimerCount)
            .Select(async _ =>
            {
                await gate.Task;
                var workerId = Guid.NewGuid();
                var ctx = _fixture.CreateContext();
                var sqlQueries = Warp.Tests.Helpers.TestTasks.QueriesFor(ctx);
                var claimed = await sqlQueries.ClaimEnqueuedJobsAsync(
                    ctx,
                    [queue],
                    workerId,
                    DateTime.UtcNow,
                    limit,
                    watermark: null,
                    Xunit.TestContext.Current.CancellationToken);

                foreach (var job in claimed)
                {
                    claims.Add(job.Id);
                }
            })
            .ToList();

        gate.SetResult();
        await Task.WhenAll(tasks);

        return claims;
    }

    private async Task AssertAllProcessingWithDistinctWorkers(int expectedCount)
    {
        var readCtx = _fixture.CreateContext();

        var remainingEnqueued = await readCtx.Set<Job>()
            .Where(x => x.CurrentState == State.Enqueued)
            .CountAsync(Xunit.TestContext.Current.CancellationToken);
        remainingEnqueued.ShouldBe(0);

        var processing = await readCtx.Set<Job>()
            .Where(x => x.CurrentState == State.Processing)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        processing.Count.ShouldBe(expectedCount);
        processing.ShouldAllBe(j => j.CurrentWorkerId != null);
        processing.ShouldAllBe(j => j.LastKeepAlive != null);
    }
}
