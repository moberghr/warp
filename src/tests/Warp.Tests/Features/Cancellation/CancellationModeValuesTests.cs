using Shouldly;
using Warp.Core.Enums;

namespace Warp.Tests.Features.Cancellation;

[Trait("Category", "NoDb")]
public class CancellationModeValuesTests
{
    private const string WhereToLook =
        "These places tell the cancellation modes apart (#490, rule 8.5). Teach them the new value, then add it here: "
        + "PendingCancellation.Overrides (which outcomes the request replaces, in both worker modes); "
        + "CancelledFinalization.Build (the state, counters and log row the request ends the job with); "
        + "the completion statement of every provider (which outcome it lets through on a marked row); "
        + "StaleJobRecovery (how a pending request ends a job whose worker died).";

    [TimedFact]
    public void CancellationMode_NewValue_HasToBeHandledWhereTheModesAreToldApart()
    {
        Enum.GetValues<CancellationMode>().ShouldBe([CancellationMode.None, CancellationMode.Graceful, CancellationMode.GracefulFail], WhereToLook);
    }
}
