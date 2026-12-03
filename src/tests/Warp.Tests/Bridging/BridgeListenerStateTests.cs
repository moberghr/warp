using Shouldly;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;
using Warp.Core.Models;

namespace Warp.Tests.Bridging;

[Trait("Category", "NoDb")]
public class BridgeListenerStateTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    [TimedFact]
    public void StateOf_NoInstance_IsStopped()
    {
        BridgeListenerQueryService.StateOf([], Now, null, Now).ShouldBe(BridgeListenerStates.Stopped);
    }

    [TimedFact]
    public void StateOf_RunningWithoutErrors_IsRunning()
    {
        BridgeListenerQueryService.StateOf([BackgroundServiceStatus.Running], Now.AddMinutes(-1), null, Now).ShouldBe(BridgeListenerStates.Running);
    }

    [TimedFact]
    public void StateOf_AnInstanceRestarting_IsFailing()
    {
        BridgeListenerQueryService.StateOf([BackgroundServiceStatus.Running, BackgroundServiceStatus.Restarting], null, null, Now).ShouldBe(BridgeListenerStates.Failing);
    }

    [TimedFact]
    public void StateOf_RecentErrorAfterTheLastReceive_IsFailing()
    {
        BridgeListenerQueryService.StateOf([BackgroundServiceStatus.Running], Now.AddMinutes(-3), Now.AddMinutes(-1), Now).ShouldBe(BridgeListenerStates.Failing);
    }

    [TimedFact]
    public void StateOf_ErrorFollowedByAReceive_IsRunning()
    {
        BridgeListenerQueryService.StateOf([BackgroundServiceStatus.Running], Now.AddMinutes(-1), Now.AddMinutes(-2), Now).ShouldBe(BridgeListenerStates.Running);
    }

    [TimedFact]
    public void StateOf_OldErrorAndNoReceiveSince_IsRunning()
    {
        BridgeListenerQueryService.StateOf([BackgroundServiceStatus.Running], null, Now - BridgeListenerStates.FailingWindow - TimeSpan.FromSeconds(1), Now).ShouldBe(BridgeListenerStates.Running);
    }

    [TimedFact]
    public void StatKeys_GaugesAreOutsideTheCounterPrefix()
    {
        BridgeListenerStats.LastReceive("sqs:orders").StartsWith(BridgeListenerStats.CounterPrefix, StringComparison.Ordinal).ShouldBeFalse();
        BridgeListenerStats.Received("sqs:orders").ShouldBe("bridge:received:sqs:orders");
    }
}
