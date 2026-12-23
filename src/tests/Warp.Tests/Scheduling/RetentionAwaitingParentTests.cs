using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Scheduling;

// Retention against an unfinished parent (#578): a child gets ExpireAt when it completes, while its batch or message
// is still running. Both delete paths of ExpirationCleanup must keep it until the parent has ended, so the
// Orchestrator still finds the children and ends the parent, and the parent's continuation is released. The
// Orchestrator tests arrange through the cleanup itself (never by deleting children by hand): a parent with no
// children left is a state the cleanup no longer produces, and nothing ends it.
[GenerateDatabaseTests]
public abstract class RetentionAwaitingParentTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected RetentionAwaitingParentTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task RunCountBasedCleanup_CompletedChildrenOfARunningBatch_KeepsThem()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batchId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(batchId, JobKind.Batch, 3));
        var completed = new[] { Child(batchId, State.Completed, -2), Child(batchId, State.Completed, -1) };
        ctx.Set<Job>().AddRange(completed);
        ctx.Set<Job>().Add(Child(batchId, State.Processing, null));
        for (var i = 1; i <= 3; i++)
        {
            ctx.Set<Job>().Add(Standalone(i));
        }

        await ctx.SaveChangesAsync(ct);

        // Five expirable rows over a limit of three: the two oldest are the running batch's finished children.
        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 3, batchSize: 1000, CancellationToken.None);

        var ids = completed.Select(x => x.Id).ToList();
        var kept = await _fixture.CreateContext().Set<Job>()
            .Where(x => ids.Contains(x.Id))
            .CountAsync(ct);
        kept.ShouldBe(2, "the finished children of a batch that is still running must outlive the count trim");
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_OldestExpirableRowsHeldByARunningBatch_SkipsThemAndTrimsTheRest()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batchId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(batchId, JobKind.Batch, 3));
        var held = new[] { Child(batchId, State.Completed, -20), Child(batchId, State.Completed, -10) };
        ctx.Set<Job>().AddRange(held);
        ctx.Set<Job>().Add(Child(batchId, State.Processing, null));
        var standalone = Enumerable.Range(1, 5)
            .Select(Standalone)
            .ToList();
        ctx.Set<Job>().AddRange(standalone);
        await ctx.SaveChangesAsync(ct);

        // The two oldest expirable rows are held by the running batch; five others are over a limit of three.
        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 3, batchSize: 1, CancellationToken.None);

        deleted.ShouldBe(2);
        var remaining = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.ExpireAt != null)
            .Select(x => x.Id)
            .ToListAsync(ct);
        remaining.ShouldBe(
            [.. held.Select(x => x.Id), .. standalone.Skip(2).Select(x => x.Id)],
            ignoreOrder: true,
            "the trim skips the held children and deletes the oldest of the others, one batch at a time");
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_CompletedChildrenOfARoutedMessage_KeepsThem()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var messageId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(messageId, JobKind.Message, 0));
        var completed = new[] { Child(messageId, State.Completed, -2), Child(messageId, State.Completed, -1) };
        ctx.Set<Job>().AddRange(completed);
        ctx.Set<Job>().Add(Child(messageId, State.Processing, null));
        for (var i = 1; i <= 3; i++)
        {
            ctx.Set<Job>().Add(Standalone(i));
        }

        await ctx.SaveChangesAsync(ct);

        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 3, batchSize: 1000, CancellationToken.None);

        var ids = completed.Select(x => x.Id).ToList();
        var kept = await _fixture.CreateContext().Set<Job>()
            .Where(x => ids.Contains(x.Id))
            .CountAsync(ct);
        kept.ShouldBe(2, "the finished children of a message that is still running must outlive the count trim");
    }

    [TimedFact]
    public async Task RunCleanup_ExpiredChildOfABatchRunningPastTheRetention_KeepsIt()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batchId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(batchId, JobKind.Batch, 2));
        var finished = Child(batchId, State.Completed, -1);
        ctx.Set<Job>().Add(finished);
        ctx.Set<Job>().Add(Child(batchId, State.Processing, null));
        await ctx.SaveChangesAsync(ct);

        // A batch that runs longer than JobExpirationTimeout: its first child's expiry has passed.
        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCleanupAsync(CancellationToken.None);

        var kept = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == finished.Id)
            .AnyAsync(ct);
        kept.ShouldBeTrue("a finished child of a batch that is still running must outlive the age sweep");
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_ParentBecomesALeafBehindTheCursor_TakesItBeforeANewerJob()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batch = Parent(Guid.NewGuid(), JobKind.Batch, 1);
        batch.CurrentState = State.Completed;
        batch.ExpireAt = DateTime.UtcNow.AddHours(1);
        var child = Child(batch.Id, State.Completed, null);
        child.ExpireAt = DateTime.UtcNow.AddHours(2);
        var newer = Standalone(3);
        ctx.Set<Job>().AddRange(batch, child, newer);
        await ctx.SaveChangesAsync(ct);

        // One row a batch, two over a limit of one. The finished batch expires first but has a child, so the first
        // batch takes the child; the batch is then the oldest row that may go, behind the cursor the child left.
        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 1, batchSize: 1, CancellationToken.None);

        deleted.ShouldBe(2);
        var remaining = await _fixture.CreateContext().Set<Job>()
            .Select(x => x.Id)
            .ToListAsync(ct);
        remaining.ShouldBe([newer.Id], "the trim takes the oldest row that may go, not a newer job past the cursor");
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_SeveralParentsBecomeLeavesBehindHeldRows_TakesThemOldestFirst()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var runningId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(runningId, JobKind.Batch, 3));
        ctx.Set<Job>().AddRange(Child(runningId, State.Completed, 1), Child(runningId, State.Completed, 2), Child(runningId, State.Processing, null));
        var first = FinishedBatch(3);
        var second = FinishedBatch(4);
        var firstChild = Child(first.Id, State.Completed, 5);
        var secondChild = Child(second.Id, State.Completed, 6);
        var newer = new[] { Standalone(7), Standalone(8) };
        ctx.Set<Job>().AddRange(first, second, firstChild, secondChild);
        ctx.Set<Job>().AddRange(newer);
        await ctx.SaveChangesAsync(ct);

        // One row a batch, four over a limit of two, the running batch's finished children expiring before all of it.
        // Each finished batch becomes a leaf behind the cursor its child left; both go before the two newer jobs.
        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 2, batchSize: 1, CancellationToken.None);

        deleted.ShouldBe(4);
        var remaining = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id != runningId)
            .Where(x => x.ParentJobId != runningId)
            .Select(x => x.Id)
            .ToListAsync(ct);
        remaining.ShouldBe(newer.Select(x => x.Id), ignoreOrder: true, "the trim takes the oldest rows that may go, not newer jobs past the cursor");
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_TwoParentsFreedByOneBatchAndRoomForOne_TakesTheOlderAndKeepsTheOther()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();

        // The newer parent has the lower id and is written first, so a read in id or insertion order returns it first:
        // only the sort by expiry puts the older one first.
        var newerParent = FinishedBatch(2);
        newerParent.Id = new Guid("00000000-0000-0000-0000-000000000001");
        var olderParent = FinishedBatch(1);
        olderParent.Id = new Guid("00000000-0000-0000-0000-000000000002");
        ctx.Set<Job>().Add(newerParent);
        await ctx.SaveChangesAsync(ct);
        ctx.Set<Job>().AddRange(olderParent, Child(olderParent.Id, State.Completed, 3), Child(newerParent.Id, State.Completed, 4));
        var newer = new[] { Standalone(5), Standalone(6) };
        ctx.Set<Job>().AddRange(newer);
        await ctx.SaveChangesAsync(ct);

        // Two rows a batch, three over a limit of three. The first batch takes both children and frees both parents
        // behind the cursor; the second has room for one of them.
        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 3, batchSize: 2, CancellationToken.None);

        deleted.ShouldBe(3);
        var remaining = await _fixture.CreateContext().Set<Job>()
            .Select(x => x.Id)
            .ToListAsync(ct);
        remaining.ShouldBe([newerParent.Id, .. newer.Select(x => x.Id)], ignoreOrder: true);
    }

    [TimedFact]
    public async Task RunCleanup_ExpiredChildOfAnAwaitingParent_KeepsIt()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var parent = Parent(Guid.NewGuid(), JobKind.Batch, 1);
        parent.CurrentState = State.Awaiting;
        var finished = Child(parent.Id, State.Completed, -1);
        ctx.Set<Job>().AddRange(parent, finished);
        await ctx.SaveChangesAsync(ct);

        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCleanupAsync(CancellationToken.None);

        deleted.ShouldBe(0);
        var kept = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == finished.Id)
            .AnyAsync(ct);
        kept.ShouldBeTrue("a parent in Awaiting has not ended, so it holds its finished child");
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_ChildOfAnAwaitingParent_NeitherCountsNorDeletesIt()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var parent = Parent(Guid.NewGuid(), JobKind.Batch, 1);
        parent.CurrentState = State.Awaiting;
        var finished = Child(parent.Id, State.Completed, 1);
        var standalone = Standalone(2);
        ctx.Set<Job>().AddRange(parent, finished, standalone);
        await ctx.SaveChangesAsync(ct);

        // Counted, the child would put the table one over the limit and, as the oldest leaf, be the row trimmed.
        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 1, batchSize: 10, CancellationToken.None);

        deleted.ShouldBe(0);
        var remaining = await _fixture.CreateContext().Set<Job>()
            .CountAsync(ct);
        remaining.ShouldBe(3);
    }

    [TimedFact]
    public async Task RunCleanup_ExpiredChildOfAFinishedBatch_DeletesIt()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batch = FinishedBatch(2);
        var finished = Child(batch.Id, State.Completed, -1);
        ctx.Set<Job>().AddRange(batch, finished);
        await ctx.SaveChangesAsync(ct);

        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCleanupAsync(CancellationToken.None);

        deleted.ShouldBe(1);
        var kept = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == finished.Id)
            .AnyAsync(ct);
        kept.ShouldBeFalse("once its batch has ended, an expired child may go again");
    }

    [TimedFact]
    public async Task RunCleanup_OnlyHeldChildrenExpired_StillDeletesOldServerLogs()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var serverId = Guid.NewGuid();
        ctx.Set<Server>().Add(new Server
        {
            Id = serverId,
            StartedTime = DateTime.UtcNow,
            LastHeartbeatTime = DateTime.UtcNow,
            ServiceCount = 1,
        });
        var batchId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(batchId, JobKind.Batch, 2));
        ctx.Set<Job>().AddRange(Child(batchId, State.Completed, -1), Child(batchId, State.Processing, null));
        var oldLog = new ServerLog
        {
            ServerId = serverId,
            Status = "Info",
            Message = "Old log",
            Timestamp = DateTime.UtcNow.AddDays(-2),
        };
        ctx.Set<ServerLog>().Add(oldLog);
        await ctx.SaveChangesAsync(ct);

        // The only expired job is held by the running batch, so the run deletes no job.
        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCleanupAsync(CancellationToken.None);

        deleted.ShouldBe(0);
        var logKept = await _fixture.CreateContext().Set<ServerLog>()
            .Where(x => x.Id == oldLog.Id)
            .AnyAsync(ct);
        logKept.ShouldBeFalse("server-log retention must not wait for a running batch to end");
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_FinishedBatchAndItsChild_CountsBothRows()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batch = Parent(Guid.NewGuid(), JobKind.Batch, 1);
        batch.CurrentState = State.Completed;
        batch.ExpireAt = DateTime.UtcNow.AddHours(2);
        var child = Child(batch.Id, State.Completed, null);
        child.ExpireAt = DateTime.UtcNow.AddHours(1);
        ctx.Set<Job>().AddRange(batch, child);
        await ctx.SaveChangesAsync(ct);

        // Two rows with an expiry over a limit of one. The batch still has its child, so only the child can go now.
        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 1, batchSize: 1000, CancellationToken.None);

        deleted.ShouldBe(1, "the count is every row with an expiry, the finished batch included, not only the leaves");
        var remaining = await _fixture.CreateContext().Set<Job>()
            .Select(x => x.Id)
            .ToListAsync(ct);
        remaining.ShouldBe([batch.Id]);
    }

    [TimedFact]
    public async Task RunCleanup_OldestExpiredRowsHeldByARunningBatch_SkipsThemAndDeletesTheRestInOneRun()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batchId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(batchId, JobKind.Batch, 3));
        var held = new[] { Child(batchId, State.Completed, -20), Child(batchId, State.Completed, -10) };
        ctx.Set<Job>().AddRange(held);
        ctx.Set<Job>().Add(Child(batchId, State.Processing, null));
        ctx.Set<Job>().AddRange(Standalone(-3), Standalone(-2), Standalone(-1));
        await ctx.SaveChangesAsync(ct);

        // One row a batch: the run goes on past the two held rows, batch after batch, until nothing expired is left.
        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System, batchSize: 1)
            .RunCleanupAsync(CancellationToken.None);

        deleted.ShouldBe(3);
        var remaining = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.ExpireAt != null)
            .Select(x => x.Id)
            .ToListAsync(ct);
        remaining.ShouldBe(held.Select(x => x.Id), ignoreOrder: true, "the age pass keeps the held children and deletes every other expired row in one run");
    }

    [TimedFact]
    public async Task RunCleanup_MoreBatchesThanARunMayTake_StopsAtTheCapAndTheNextRunTakesTheRest()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var rows = Warp.Worker.Services.ExpirationCleanup<TestContext>.MaxJobBatchesPerRun + 1;
        ctx.Set<Job>().AddRange(Enumerable.Range(1, rows).Select(x => Standalone(-x)));
        await ctx.SaveChangesAsync(ct);

        // One row a batch: one run is one transaction, so it stops at the cap and the host's rerun takes the rest.
        var first = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System, batchSize: 1)
            .RunCleanupAsync(CancellationToken.None);
        var second = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System, batchSize: 1)
            .RunCleanupAsync(CancellationToken.None);

        first.ShouldBe(Warp.Worker.Services.ExpirationCleanup<TestContext>.MaxJobBatchesPerRun);
        second.ShouldBe(1);
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_MoreBatchesThanARunMayTake_StopsAtTheCapAndTheNextRunTakesTheRest()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var rows = Warp.Worker.Services.ExpirationCleanup<TestContext>.MaxJobBatchesPerRun + 1;
        ctx.Set<Job>().AddRange(Enumerable.Range(1, rows).Select(Standalone));
        await ctx.SaveChangesAsync(ct);

        // One row a batch and no row allowed: the trim stops at the cap like the age pass, and the rerun takes the rest.
        var first = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 0, batchSize: 1, CancellationToken.None);
        var second = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 0, batchSize: 1, CancellationToken.None);

        first.ShouldBe(Warp.Worker.Services.ExpirationCleanup<TestContext>.MaxJobBatchesPerRun);
        second.ShouldBe(1);
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_ChainOfFinishedBatchesBeforeHeldRows_ReadsCandidatesOnceAndTakesTheChainFirst()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var outer = FinishedBatch(1);
        var middle = FinishedBatch(2);
        middle.ParentJobId = outer.Id;
        var inner = FinishedBatch(3);
        inner.ParentJobId = middle.Id;
        var leaf = Child(inner.Id, State.Completed, 5);
        var runningId = Guid.NewGuid();
        var newer = new[] { Standalone(8), Standalone(9) };
        ctx.Set<Job>().AddRange(outer, middle, inner, leaf, Parent(runningId, JobKind.Batch, 3));
        ctx.Set<Job>().AddRange(Child(runningId, State.Completed, 6), Child(runningId, State.Completed, 7), Child(runningId, State.Processing, null));
        ctx.Set<Job>().AddRange(newer);
        await ctx.SaveChangesAsync(ct);

        // One row a batch, four over a limit of two. The leaf goes first; each batch above it then becomes a leaf behind
        // the cursor and fills the next batch on its own, so the candidates are read once, not once per batch (each read
        // from the cursor would walk the running batch's held children again).
        var (deleted, reads) = await RunCountedTrimAsync(maxCount: 2, batchSize: 1);

        deleted.ShouldBe(4);
        reads.ShouldBe(1, "the cached parents fill each later batch, so the query from the cursor is not sent again");
        var remaining = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id != runningId)
            .Where(x => x.ParentJobId != runningId)
            .Select(x => x.Id)
            .ToListAsync(ct);
        remaining.ShouldBe(newer.Select(x => x.Id), ignoreOrder: true, "the chain goes before the newer jobs");
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_ReadComesBackShortAndAChainFollows_DoesNotReadAgain()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var outer = FinishedBatch(1);
        var middle = FinishedBatch(2);
        middle.ParentJobId = outer.Id;
        var inner = FinishedBatch(3);
        inner.ParentJobId = middle.Id;
        var leaf = Child(inner.Id, State.Completed, 5);
        var runningId = Guid.NewGuid();
        ctx.Set<Job>().AddRange(outer, middle, inner, leaf, Parent(runningId, JobKind.Batch, 3));
        ctx.Set<Job>().AddRange(Child(runningId, State.Completed, 6), Child(runningId, State.Completed, 7), Child(runningId, State.Processing, null));
        await ctx.SaveChangesAsync(ct);

        // Two rows a batch, none allowed. The first read finds only the leaf (short: the rest past it is held); each
        // batch after it carries one freed parent, and a read from the cursor would walk the held children again.
        var (deleted, reads) = await RunCountedTrimAsync(maxCount: 0, batchSize: 2);

        deleted.ShouldBe(4);
        reads.ShouldBe(1, "once a read comes back short, the run does not read the same range again");
        var remaining = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id != runningId)
            .Where(x => x.ParentJobId != runningId)
            .CountAsync(ct);
        remaining.ShouldBe(0);
    }

    [TimedFact]
    public async Task RunCountBasedCleanup_ParentPastTheCursorFreedAfterAShortRead_TakesItInTheSameRun()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batch = FinishedBatch(9);
        var child = Child(batch.Id, State.Completed, 5);
        var runningId = Guid.NewGuid();
        ctx.Set<Job>().AddRange(batch, child, Parent(runningId, JobKind.Batch, 2));
        ctx.Set<Job>().AddRange(Child(runningId, State.Completed, 6), Child(runningId, State.Processing, null));
        await ctx.SaveChangesAsync(ct);

        // The batch expires after its child, so after the short first read it lies past the cursor; no read is sent
        // again, so it must be carried like a parent behind the cursor.
        var (deleted, reads) = await RunCountedTrimAsync(maxCount: 0, batchSize: 2);

        deleted.ShouldBe(2);
        reads.ShouldBe(1);
        var gone = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == batch.Id || x.Id == child.Id)
            .AnyAsync(ct);
        gone.ShouldBeFalse();
    }

    [TimedFact]
    public async Task RunOrchestration_CountTrimRanBeforeThePass_EndsTheBatchAndReleasesItsContinuation()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batchId = Guid.NewGuid();
        var continuationId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(batchId, JobKind.Batch, 2));
        ctx.Set<Job>().AddRange(Child(batchId, State.Completed, -2), Child(batchId, State.Completed, -1));
        var waiting = AddContinuation(ctx, batchId, continuationId);
        await ctx.SaveChangesAsync(ct);

        // Arrange through the cleanup itself, so the parent is left exactly as it leaves it: every child finished
        // and expired, and the count trim, asked to keep nothing, ran before the Orchestrator's pass.
        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 0, batchSize: 1000, CancellationToken.None);

        await RunOrchestrationTwiceAsync();

        var read = _fixture.CreateContext();
        var batch = await read.Set<Job>()
            .Where(x => x.Id == batchId)
            .SingleAsync(ct);
        batch.CurrentState.ShouldBe(State.Completed, "a batch whose children all completed must end");
        var grandchild = await read.Set<Job>()
            .Where(x => x.Id == waiting.Id)
            .SingleAsync(ct);
        grandchild.CurrentState.ShouldBe(State.Enqueued, "the batch's continuation must be released");
    }

    [TimedFact]
    public async Task RunOrchestration_CountTrimRanThenTheLastChildCompletes_EndsTheBatchAndReleasesItsContinuation()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var batchId = Guid.NewGuid();
        var continuationId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(batchId, JobKind.Batch, 3));
        ctx.Set<Job>().AddRange(Child(batchId, State.Completed, -2), Child(batchId, State.Completed, -1));
        var last = Child(batchId, State.Processing, null);
        ctx.Set<Job>().Add(last);
        var waiting = AddContinuation(ctx, batchId, continuationId);
        await ctx.SaveChangesAsync(ct);

        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 0, batchSize: 1000, CancellationToken.None);
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == last.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.CurrentState, State.Completed), ct);

        await RunOrchestrationTwiceAsync();

        var read = _fixture.CreateContext();
        var batch = await read.Set<Job>()
            .Where(x => x.Id == batchId)
            .SingleAsync(ct);
        batch.CurrentState.ShouldBe(State.Completed);
        var grandchild = await read.Set<Job>()
            .Where(x => x.Id == waiting.Id)
            .SingleAsync(ct);
        grandchild.CurrentState.ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunOrchestration_CountTrimRanBeforeTheMessagesPass_EndsTheMessage()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var ctx = _fixture.CreateContext();
        var messageId = Guid.NewGuid();
        ctx.Set<Job>().Add(Parent(messageId, JobKind.Message, 0));
        ctx.Set<Job>().AddRange(Child(messageId, State.Completed, -2), Child(messageId, State.Completed, -1));
        await ctx.SaveChangesAsync(ct);

        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount: 0, batchSize: 1000, CancellationToken.None);

        await RunOrchestrationTwiceAsync();

        var message = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == messageId)
            .SingleAsync(ct);
        message.CurrentState.ShouldBe(State.Completed, "a message whose handlers all completed must end");
    }

    private static Job Parent(Guid id, JobKind kind, int jobCount) =>
        new()
        {
            Id = id,
            Kind = kind,
            CurrentState = State.Processing,
            CreateTime = DateTime.UtcNow.AddHours(-3),
            ScheduleTime = DateTime.UtcNow.AddHours(-3),
            Queue = "default",
            JobCount = jobCount,
        };

    private static Job Child(Guid parentId, State state, int? expiredHoursAgo) =>
        new()
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = state,
            CreateTime = DateTime.UtcNow.AddHours(-3),
            ScheduleTime = DateTime.UtcNow.AddHours(-3),
            Queue = "default",
            ParentJobId = parentId,
            ExpireAt = expiredHoursAgo is { } hours ? DateTime.UtcNow.AddHours(hours) : null,
        };

    private static Job FinishedBatch(int expiresInHours)
    {
        var batch = Parent(Guid.NewGuid(), JobKind.Batch, 1);
        batch.CurrentState = State.Completed;
        batch.ExpireAt = DateTime.UtcNow.AddHours(expiresInHours);

        return batch;
    }

    private static Job Standalone(int expiresInHours) =>
        new()
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ExpireAt = DateTime.UtcNow.AddHours(expiresInHours),
        };

    private static Job AddContinuation(DbContext ctx, Guid parentId, Guid continuationId)
    {
        ctx.Set<Job>().Add(new Job
        {
            Id = continuationId,
            Kind = JobKind.Batch,
            CurrentState = State.Awaiting,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ParentJobId = parentId,
            JobCount = 1,
        });
        var grandchild = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Awaiting,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ParentJobId = continuationId,
        };
        ctx.Set<Job>().Add(grandchild);

        return grandchild;
    }

    // Two passes, as OrchestrationTaskTests does: the first ends the parent, the second releases its continuation.
    private async Task RunOrchestrationTwiceAsync()
    {
        await Warp.Tests.Helpers.TestTasks.CreateOrchestrator(_fixture.CreateContext(), TimeProvider.System, TimeSpan.FromDays(1))
            .RunOrchestrationCoreAsync(CancellationToken.None);
        await Warp.Tests.Helpers.TestTasks.CreateOrchestrator(_fixture.CreateContext(), TimeProvider.System, TimeSpan.FromDays(1))
            .RunOrchestrationCoreAsync(CancellationToken.None);
    }

    private async Task<(int Deleted, int Reads)> RunCountedTrimAsync(int maxCount, int batchSize)
    {
        var counter = new CandidateReadCounter();
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        await using var counted = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(counter).Options);
        var deleted = await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(counted, TimeProvider.System)
            .RunCountBasedCleanupAsync(maxCount, batchSize, CancellationToken.None);

        return (deleted, counter.Count);
    }

    // Counts the trim's candidate reads: its one statement ordered by the expiry (the count, the parent read and the
    // deletes are not), whatever the provider quotes the column with.
    private sealed class CandidateReadCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var orderBy = command.CommandText.IndexOf("ORDER BY", StringComparison.OrdinalIgnoreCase);
            if (orderBy >= 0 && command.CommandText.IndexOf("expire", orderBy, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Interlocked.Increment(ref _count);
            }

            return ValueTask.FromResult(result);
        }
    }
}
