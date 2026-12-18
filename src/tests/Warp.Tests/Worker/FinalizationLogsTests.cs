using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Worker.Logging;

namespace Warp.Tests.Worker;

[Trait("Category", "NoDb")]
public class FinalizationLogsTests
{
    [TimedFact]
    public void Build_FailureWithAVeryLongMessage_KeepsTheStartOfMessageAndExceptionWithinTheirCaps()
    {
        var error = new InvalidOperationException("start-" + new string('x', 100_000));
        var job = new Job { Id = Guid.NewGuid(), CurrentState = State.Failed };

        var log = FinalizationLogs.Build(job, error, 1, Guid.NewGuid(), DateTime.UtcNow, outcome: null).Single();

        log.Message.ShouldNotBeNull().Length.ShouldBe(FinalizationLogs.MaxMessageLength);
        log.Message.ShouldStartWith("start-");
        log.Message.ShouldEndWith("…");
        log.Exception.ShouldNotBeNull().Length.ShouldBe(FinalizationLogs.MaxExceptionLength);
        log.Exception.ShouldStartWith("System.InvalidOperationException: start-");
    }

    [TimedFact]
    public void Build_RetriedFailureWithAVeryLongMessage_CapsTheFailedRow()
    {
        var error = new InvalidOperationException(new string('x', 100_000));
        var job = new Job { Id = Guid.NewGuid(), CurrentState = State.Enqueued, ScheduleTime = DateTime.UtcNow };

        var failed = FinalizationLogs.Build(job, error, 1, Guid.NewGuid(), DateTime.UtcNow, outcome: null)[0];

        failed.EventType.ShouldBe("Failed");
        failed.Message.ShouldNotBeNull().Length.ShouldBeLessThanOrEqualTo(FinalizationLogs.MaxMessageLength);
        failed.Exception.ShouldNotBeNull().Length.ShouldBeLessThanOrEqualTo(FinalizationLogs.MaxExceptionLength);
    }

    [TimedFact]
    public void Build_CutAtASurrogatePair_NeverSplitsIt()
    {
        // The pair straddles the cut: the cap leaves it out whole rather than keeping a lone high surrogate.
        var message = new string('x', FinalizationLogs.MaxMessageLength - 2) + "😀" + new string('y', 10);
        var job = new Job { Id = Guid.NewGuid(), CurrentState = State.Failed };

        var log = FinalizationLogs.Build(job, new InvalidOperationException(message), 1, Guid.NewGuid(), DateTime.UtcNow, outcome: null).Single();

        log.Message.ShouldNotBeNull().Length.ShouldBeLessThanOrEqualTo(FinalizationLogs.MaxMessageLength);
        char.IsHighSurrogate(log.Message[^2]).ShouldBeFalse();
    }

    [TimedFact]
    public void Build_ShortFailure_IsStoredWhole()
    {
        var error = new InvalidOperationException("boom");
        var job = new Job { Id = Guid.NewGuid(), CurrentState = State.Failed };

        var log = FinalizationLogs.Build(job, error, 1, Guid.NewGuid(), DateTime.UtcNow, outcome: null).Single();

        log.Message.ShouldBe("boom");
        log.Exception.ShouldBe(error.ToString());
    }
}
