using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Worker;

namespace Warp.Tests.Worker;

[Trait("Category", "NoDb")]
public class NeverRunDecisionTests
{
    // Over every reason, so a new one has to be placed on a side.
    [TimedFact]
    public void Stands_EveryReason_OnlyRetrysAnswersDoNot()
    {
        var ignored = Enum.GetValues<OutcomeReason>()
            .Where(x => !NeverRunDecision.Stands(new JobOutcome { State = State.Scheduled, Reason = x }));

        ignored.ShouldBe([OutcomeReason.Retry, OutcomeReason.RetryExhausted, OutcomeReason.NonRetryable], ignoreOrder: true);
    }

    [TimedFact]
    public void Stands_OutcomeWithoutAReason_Stands() =>
        NeverRunDecision.Stands(new JobOutcome { State = State.Enqueued }).ShouldBeTrue();

    [TimedFact]
    public void Stands_NothingDecided_DoesNotStand() =>
        NeverRunDecision.Stands(null).ShouldBeFalse();
}
