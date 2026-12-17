using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.TestData.Handlers;
using Warp.Tests.TestData.Sagas;
using Warp.Worker;

namespace Warp.Tests.Worker;

[Trait("Category", "NoDb")]
public class NeverStartedHandBackTests
{
    private const string Handler = "Some.Handler, Some.Assembly";

    // A handler found by type for the attempt is not a routing decision; a routed message's child keeps its handler, and
    // so does a job whose type this host cannot resolve: it may be such a child of a message this host does not know.
    [TimedTheory]
    [InlineData(typeof(UnitRequest), null)]
    [InlineData(typeof(BarrierStartMessage), Handler)]
    [InlineData(null, Handler)]
    public void Apply_JobWithAHandlerType_KeepsItOnlyForAMessageOrAnUnknownType(Type? jobType, string? expected)
    {
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Type = jobType?.AssemblyQualifiedName ?? "Not.Loaded.Type, Not.Loaded.Assembly",
            HandlerType = Handler,
            CurrentState = State.Processing,
            CurrentWorkerId = Guid.NewGuid(),
            LastKeepAlive = DateTime.UtcNow,
            RunId = Guid.NewGuid(),
        };

        NeverStartedHandBack.Apply(job, Guid.NewGuid(), DateTime.UtcNow, TimeSpan.FromDays(1));

        job.HandlerType.ShouldBe(expected);
        job.CurrentState.ShouldBe(State.Enqueued);
        job.RunId.ShouldBeNull();
        job.CurrentWorkerId.ShouldBeNull();
        job.LastKeepAlive.ShouldBeNull();
    }
}
