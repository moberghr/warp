using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker.Services;

namespace Warp.Tests.Orchestration;

// #490: the cancellation mode is a concurrency token on Warp's context, and the Orchestrator reads the parents it
// finalizes without a lock. A message deleted between that read and the save must cost only itself one pass.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class OrchestratorParentConflictTestsBase : IntegrationTestBase
{
    private const string AfterDeletedQueue = "after-deleted";
    private const string AfterOtherQueue = "after-other";

    protected OrchestratorParentConflictTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedFact]
    public async Task ExecuteAsync_ParentDeletedBetweenReadAndSave_FinalizesTheOthersAndTakesItUpNextPass()
    {
        SqliteSkip.When(Fixture, "The pass holds SQLite's one write lock from its start, so no delete can commit in between.");

        // Arrange: two messages whose handlers are all done, before any host runs.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var deleted = Guid.NewGuid();
        var other = Guid.NewGuid();
        var afterDeleted = Guid.NewGuid();
        var afterOther = Guid.NewGuid();
        await using (var arrange = Fixture.CreateContext())
        {
            foreach (var message in new[] { deleted, other })
            {
                arrange.Set<Job>().Add(NewJob(message, JobKind.Message, State.Processing, parent: null));
                arrange.Set<Job>().Add(NewJob(Guid.NewGuid(), JobKind.Job, State.Completed, message));
            }

            // Each waits on its message, on a queue no worker here drains, so it stays where a pass puts it.
            arrange.Set<Job>().Add(NewJob(afterDeleted, JobKind.Job, State.Awaiting, deleted, AfterDeletedQueue));
            arrange.Set<Job>().Add(NewJob(afterOther, JobKind.Job, State.Awaiting, other, AfterOtherQueue));

            await arrange.SaveChangesAsync(ct);
        }

        var delete = new DeleteBeforeParentSave(Fixture, deleted);
        var signals = new ServerTaskSignals<TestContext>();
        var wakes = new WakeCounts();
        using var deletedWakes = signals.SubscribeJobEnqueued([AfterDeletedQueue], () => wakes.AfterDeleted++);
        using var otherWakes = signals.SubscribeJobEnqueued([AfterOtherQueue], () => wakes.AfterOther++);
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                // Passes run only when the test asks.
                cfg.OrchestrationInterval = null;
                cfg.MessageRoutingInterval = null;
                cfg.StaleJobRecoveryInterval = null;
            },
            services => services
                .AddServerContextInterceptor(delete)
                .AddSingleton(signals));

        // Act: a failed pass would throw here, which the scheduler logs as an Error.
        var first = await server.RunServerTaskInItsTransactionAsync<Orchestrator<TestContext>>(ct);

        // Assert
        delete.Fired.ShouldBeTrue("the message was not deleted in the window");
        first.ShouldNotBeNull();
        (await server.GetJob(other)).CurrentState.ShouldBe(State.Completed);
        var postponed = await server.GetJob(deleted);
        postponed.CurrentState.ShouldBe(State.Processing);
        postponed.CancellationMode.ShouldBe(CancellationMode.Graceful);
        signals.TakeFinalizedParents(TimeSpan.FromDays(1)).Parents.ShouldContain(deleted, "the next pass was not told about it");

        // Nothing else of the postponed message went out with the others: its continuation waits, unannounced.
        (await server.GetJob(afterDeleted)).CurrentState.ShouldBe(State.Awaiting);
        (await server.GetJob(afterOther)).CurrentState.ShouldBe(State.Enqueued);
        wakes.ShouldBe(new WakeCounts { AfterDeleted = 0, AfterOther = 1 });
        await AssertNoLogOrOutcomeAsync(server, ct);

        await server.RunServerTaskInItsTransactionAsync<Orchestrator<TestContext>>(ct);
        (await server.GetJob(deleted)).CurrentState.ShouldBe(State.Completed);
        (await server.GetJob(afterDeleted)).CurrentState.ShouldBe(State.Enqueued);
        wakes.ShouldBe(new WakeCounts { AfterDeleted = 1, AfterOther = 1 });
        await AssertNoLogOrOutcomeAsync(server, ct);
    }

    // The Orchestrator logs and counts nothing for a message it finalizes, so there is nothing to write twice.
    // Should that change, a postponed message must get its row and its count in the pass that finalizes it only.
    private async Task AssertNoLogOrOutcomeAsync(WarpTestServer server, CancellationToken ct)
    {
        await server.FlushCountersAsync(ct);
        await using var context = Fixture.CreateContext();
        (await context.Set<JobLog>().CountAsync(ct)).ShouldBe(0);
        (await context.Set<Counter>().CountAsync(x => x.Key.StartsWith("stats:"), ct)).ShouldBe(0);
        (await context.Set<Statistic>().CountAsync(x => x.Key.StartsWith("stats:"), ct)).ShouldBe(0);
    }

    private static Job NewJob(Guid id, JobKind kind, State state, Guid? parent, string queue = "default") =>
        new()
        {
            Id = id,
            Kind = kind,
            CurrentState = state,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = queue,
            ParentJobId = parent,
        };

    private sealed record WakeCounts
    {
        public int AfterDeleted { get; set; }

        public int AfterOther { get; set; }
    }

    // Marks the message from another connection as the pass starts to save it, so always after its read.
    private sealed class DeleteBeforeParentSave(IDatabaseFixture fixture, Guid messageId) : SaveChangesInterceptor
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var savesMessage = eventData.Context!.ChangeTracker
                .Entries<Job>()
                .Any(x => x.Entity.Id == messageId);
            if (savesMessage && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await using var context = fixture.CreateContext();
                await context.Set<Job>()
                    .Where(x => x.Id == messageId)
                    .ExecuteUpdateAsync(x => x.SetProperty(p => p.CancellationMode, CancellationMode.Graceful), cancellationToken);
            }

            return result;
        }
    }
}
