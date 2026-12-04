using Shouldly;
using Warp.Core.Bridging;

namespace Warp.Tests.Bridging;

// The send handler's in-memory add (§2.19): it never waits and never throws, so a full queue costs the Bridges page a
// count, never a send.
[Trait("Category", "NoDb")]
public sealed class BridgeSendRecorderTests
{
    private const int Capacity = 10_000;

    [TimedFact]
    public void Record_PastCapacity_KeepsTheFirstSamplesAndReportsEachDrop()
    {
        var recorder = new BridgeSendRecorder();
        var dropped = 0;

        for (var i = 0; i < Capacity + 3; i++)
        {
            if (!recorder.Record(new BridgeSendSample("sqs", "memory://out", Succeeded: true, 1, DateTime.UtcNow)))
            {
                dropped++;
            }
        }

        // Every drop is reported at the producer (and tracked in DroppedRecordCounters, process-wide, which a server in
        // another test may drain at any time, so it is not asserted here).
        dropped.ShouldBe(3);
        recorder.Reader.Count.ShouldBe(Capacity);
    }
}
