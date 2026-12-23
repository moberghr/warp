using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.FaultSuite.Ledger;
using Warp.Tests.TestData;
using Warp.Worker;

namespace Warp.Tests.FaultSuite;

// The fault suite's ledger reads Warp's rows through copies of Warp's internal names (it compiles against the public
// API only). A rename on either side must fail here, not turn every real trial's ledger red or, worse, blind.
[Trait("Category", "NoDb")]
public sealed class LedgerNamesTests
{
    [TimedFact]
    public void LedgerCopies_EveryStatKeyAndEventType_EqualWarpsOwnConstant()
    {
        var pairs = new (string Copy, string Warp)[]
        {
            (LedgerStatKeys.Succeeded, OutcomeStatKeys.Succeeded),
            (LedgerStatKeys.Failed, OutcomeStatKeys.Failed),
            (LedgerStatKeys.Requeued, OutcomeStatKeys.Requeued),
            (LedgerStatKeys.RequeuedRecovery, OutcomeStatKeys.Reason(OutcomeStatKeys.RequeuedToken, OutcomeReason.Recovery)),
            (LedgerEventTypes.Log, JobLogEventTypes.Log),
            (LedgerEventTypes.Progress, JobLogEventTypes.Progress),
            (LedgerEventTypes.Processing, JobLogEventTypes.Processing),
            (LedgerEventTypes.Enqueued, JobLogEventTypes.Enqueued),
            (LedgerEventTypes.Scheduled, JobLogEventTypes.Scheduled),
            (LedgerEventTypes.Requeued, JobLogEventTypes.Requeued),
            (LedgerEventTypes.Completed, JobLogEventTypes.Completed),
            (LedgerEventTypes.Failed, JobLogEventTypes.Failed),
            (LedgerEventTypes.Deleted, JobLogEventTypes.Deleted),
            (LedgerEventTypes.Cancelled, JobLogEventTypes.Cancelled),
            (LedgerEventTypes.CancellationRequested, JobLogEventTypes.CancellationRequested),
            (LedgerEventTypes.StopHandBackMessage, NeverStartedHandBack.Message),
            (ParentLedger.Routed, JobLogEventTypes.Routed),
        };

        pairs
            .Where(x => !string.Equals(x.Copy, x.Warp, StringComparison.Ordinal))
            .Select(x => $"ledger copy '{x.Copy}' differs from Warp's '{x.Warp}'")
            .ShouldBeEmpty();

        // The terminal event types are Warp's terminal states' names, which the ledger compares with the row's state.
        LedgerEventTypes.Completed.ShouldBe(nameof(State.Completed));
        LedgerEventTypes.Failed.ShouldBe(nameof(State.Failed));
        LedgerEventTypes.Deleted.ShouldBe(nameof(State.Deleted));
    }
}
