using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Helper;

namespace Warp.Tests.Core;

/// <summary>
/// NoDb coverage for <see cref="JobHelper"/>, the one place a new job row's initial state and queue are
/// decided (publishers and the server tasks that stage jobs directly).
/// </summary>
[Trait("Category", "NoDb")]
public class JobHelperTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [TimedFact]
    public void CreateJob_ScheduledAfterNow_IsScheduled()
    {
        var job = JobHelper.CreateJob("{}", "Acme.Work", Now.AddSeconds(1), "default", null, null, Now);

        job.CurrentState.ShouldBe(State.Scheduled);
    }

    [TimedFact]
    public void CreateJob_ScheduledBeforeNow_IsEnqueued()
    {
        var job = JobHelper.CreateJob("{}", "Acme.Work", Now.AddSeconds(-1), "default", null, null, Now);

        job.CurrentState.ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public void CreateJob_ScheduledAtNow_IsEnqueued()
    {
        var job = JobHelper.CreateJob("{}", "Acme.Work", Now, "default", null, null, Now);

        job.CurrentState.ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public void CreateJob_NoQueue_UsesTheDefaultQueue()
    {
        var job = JobHelper.CreateJob("{}", "Acme.Work", null, null, null, null, Now);

        job.Queue.ShouldBe("default");
    }

    [TimedFact]
    public void CreateJob_QueueWithTheUnitSeparator_Throws()
    {
        Should.Throw<ArgumentException>(() => JobHelper.CreateJob("{}", "Acme.Work", null, "a\u001Fb", null, null, Now))
            .ParamName.ShouldBe("queue");
    }
}
