using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Scheduling;

/// <summary>
/// Scheduled activation through the real scheduler, which reads <c>RerunImmediately</c> once, at startup (§2.8, §6.23).
/// The unit tests call the task themselves, so they would still pass if the scheduler stopped rerunning it.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class ScheduledJobActivationIntegrationTestsBase : IntegrationTestBase
{
    protected ScheduledJobActivationIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    // Three due jobs, two a pass, an hour between scheduled runs: the third is activated only by the immediate rerun.
    // The jobs are on a queue no worker drains, so Enqueued is where they stay.
    [TimedFact]
    public async Task Activation_MoreDueJobsThanABatch_ActivatesThemAllWithoutWaitingForTheNextInterval()
    {
        var ctx = Fixture.CreateContext();
        var now = DateTime.UtcNow;
        ctx.Set<Job>().AddRange(Enumerable.Range(1, 3).Select(x => new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Scheduled,
            Queue = "undrained",
            Type = "TestType",
            Message = "{}",
            CreateTime = now.AddMinutes(-5),
            ScheduleTime = now.AddMinutes(-x),
        }));
        await ctx.SaveChangesAsync(Ct);

        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg =>
            {
                cfg.Queues = ["default"];
                cfg.ServerTaskBatchSize = 2;
                cfg.ScheduledActivationInterval = TimeSpan.FromHours(1);
            });

        Task<int> ScheduledAsync() => Fixture.CreateContext().Set<Job>().CountAsync(x => x.CurrentState == State.Scheduled, Ct);
        await WarpTestServer.WaitUntil("every due job is activated", async () => await ScheduledAsync() == 0, TimeSpan.FromSeconds(5), Ct);
    }

    // A job scheduled for later under a parent ran as soon as the parent completed: the Orchestrator released it to
    // Enqueued and the claim does not look at ScheduleTime. It waits in Scheduled for ScheduledJobActivation instead.
    [TimedFact]
    public async Task Schedule_UnderAParentThatCompletes_WaitsInScheduledForItsTime()
    {
        await using var server = await WarpTestServer.StartAsync(Fixture);
        var publisher = server.CreatePublisher();
        var parentId = await publisher.Enqueue(new CounterRequest());
        var scheduleTime = DateTime.UtcNow.AddHours(1);
        var childId = await publisher.Schedule(new CounterRequest(), scheduleTime, parentId);
        await publisher.SaveChangesAsync(Ct);

        await server.WaitForJobState(parentId, State.Completed);
        await server.WaitForJobState(childId, State.Scheduled);

        var child = await Fixture.CreateContext().Set<Job>().FirstAsync(x => x.Id == childId, Ct);
        child.ScheduleTime.ShouldBe(scheduleTime, TimeSpan.FromMilliseconds(1));
    }
}
