using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

// The provider's claim never abandons rows it committed (IWarpSqlQueries.ClaimEnqueuedJobsAsync, rule 6.9): the token
// stops it while its connection opens and between two queues' statements, where it returns what it took; a statement
// and the read of its rows run to their end. Its own open and close of the connection leave a connection or transaction
// the caller's context holds as they were, so the single worker's context, kept for the job, is not changed under it.
[GenerateDatabaseTests]
public abstract class ClaimCancellationTestsBase : IAsyncLifetime
{
    private static readonly string TypeUnit = typeof(UnitRequest).AssemblyQualifiedName!;

    private readonly IDatabaseFixture _fixture;

    protected ClaimCancellationTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task ClaimEnqueuedJobs_CancelledWhileTheFirstQueuesRowsAreRead_ReturnsEveryRowItLeftProcessing()
    {
        var first = await SeedJobAsync("a");
        var second = await SeedJobAsync("b");
        using var stopping = new CancellationTokenSource();

        // Cancelled as the first queue's statement has run, before its rows are read.
        await using var context = WithInterceptor(new CancelAfterFirstStatement(stopping));
        var queries = TestTasks.QueriesFor(context);

        // Act
        var claimed = await queries.ClaimEnqueuedJobsAsync(context, ["a", "b"], Guid.NewGuid(), DateTime.UtcNow, 10, null, stopping.Token);

        // Assert: the first queue's row is returned, and the second queue's statement never ran.
        claimed.Select(x => x.Id).ShouldBe([first]);
        (await ProcessingIdsAsync()).ShouldBe([first]);
        (await StateOfAsync(second)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_CancelledBeforeItStarts_ClaimsNothing()
    {
        var job = await SeedJobAsync("a");
        await using var context = _fixture.CreateContext();
        var queries = TestTasks.QueriesFor(context);

        // Act: the open is cancelled; a context whose connection was already open returns before the first statement.
        List<Job> claimed;
        try
        {
            claimed = await queries.ClaimEnqueuedJobsAsync(context, ["a"], Guid.NewGuid(), DateTime.UtcNow, 10, null, new CancellationToken(canceled: true));
        }
        catch (OperationCanceledException)
        {
            claimed = [];
        }

        // Assert
        claimed.ShouldBeEmpty();
        (await StateOfAsync(job)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_OnAClosedConnection_ClosesItAgain()
    {
        var job = await SeedJobAsync("a");
        await using var context = _fixture.CreateContext();
        var queries = TestTasks.QueriesFor(context);
        var wasOpen = context.Database.GetDbConnection().State == ConnectionState.Open;

        // Act
        var claimed = await queries.ClaimEnqueuedJobsAsync(context, ["a"], Guid.NewGuid(), DateTime.UtcNow, 10, null, Ct);

        // Assert: the single worker keeps this context for its job, and holds no connection through it.
        claimed.Select(x => x.Id).ShouldBe([job]);
        (context.Database.GetDbConnection().State == ConnectionState.Open).ShouldBe(wasOpen);
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_OnAConnectionTheCallerOpened_LeavesItOpen()
    {
        var job = await SeedJobAsync("a");
        await using var context = _fixture.CreateContext();
        var queries = TestTasks.QueriesFor(context);
        await context.Database.OpenConnectionAsync(Ct);

        // Act
        var claimed = await queries.ClaimEnqueuedJobsAsync(context, ["a", "b"], Guid.NewGuid(), DateTime.UtcNow, 10, null, Ct);

        // Assert
        claimed.Select(x => x.Id).ShouldBe([job]);
        context.Database.GetDbConnection().State.ShouldBe(ConnectionState.Open);
        await context.Database.CloseConnectionAsync();
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobs_InTheCallersTransaction_LeavesTheTransactionToTheCaller()
    {
        var job = await SeedJobAsync("a");
        await using var context = _fixture.CreateContext();
        var queries = TestTasks.QueriesFor(context);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);

        // Act
        var claimed = await queries.ClaimEnqueuedJobsAsync(context, ["a", "b"], Guid.NewGuid(), DateTime.UtcNow, 10, null, Ct);

        // Assert: the claim ran in the caller's transaction (on SQLite under its write gate), which is still the
        // caller's to end: rolled back, the claim is undone.
        claimed.Select(x => x.Id).ShouldBe([job]);
        context.Database.GetDbConnection().State.ShouldBe(ConnectionState.Open);
        await transaction.RollbackAsync(Ct);
        (await StateOfAsync(job)).ShouldBe(State.Enqueued);
    }

    private TestContext WithInterceptor(IInterceptor interceptor)
    {
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();

        return new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(interceptor).Options);
    }

    private async Task<Guid> SeedJobAsync(string queue)
    {
        var id = Guid.NewGuid();
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(new Job
        {
            Id = id,
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            Type = TypeUnit,
            Message = JsonSerializer.Serialize(new UnitRequest()),
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = queue,
        });
        await ctx.SaveChangesAsync(Ct);

        return id;
    }

    private async Task<List<Guid>> ProcessingIdsAsync()
    {
        await using var ctx = _fixture.CreateContext();

        return await ctx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.CurrentState == State.Processing)
            .Select(x => x.Id)
            .ToListAsync(Ct);
    }

    private async Task<State> StateOfAsync(Guid jobId)
    {
        await using var ctx = _fixture.CreateContext();

        return await ctx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .Select(x => x.CurrentState)
            .SingleAsync(Ct);
    }

    private sealed class CancelAfterFirstStatement(CancellationTokenSource source) : DbCommandInterceptor
    {
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            await source.CancelAsync();

            return result;
        }
    }
}
