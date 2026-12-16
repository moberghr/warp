using Shouldly;
using Warp.Core.Enums;

namespace Warp.Tests.Features.Cancellation;

[Trait("Category", "NoDb")]
public class CancellationModeValuesTests
{
    private const string WhereToLook =
        "Three places treat every cancellation as Graceful (#490). Teach them the new value, then add it here: "
        + "WarpWorkerService.CommitFinalizationAsync (its second save expects Graceful on the row, or the completion is discarded and the job stays Processing); "
        + "WarpWorkerService's cancel arm (the OperationCanceledException catch, which expects the same); "
        + "PendingCancellation.Apply (ends the job Deleted whatever the mode, in both worker modes).";

    [TimedFact]
    public void CancellationMode_NewValue_HasToBeHandledWhereOnlyGracefulIsKnown()
    {
        Enum.GetValues<CancellationMode>().ShouldBe([CancellationMode.None, CancellationMode.Graceful], WhereToLook);
    }
}
