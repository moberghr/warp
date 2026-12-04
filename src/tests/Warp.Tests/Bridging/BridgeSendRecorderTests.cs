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
    public void Record_PastCapacity_KeepsTheFirstSamplesAndDoesNotThrow()
    {
        var recorder = new BridgeSendRecorder();

        for (var i = 0; i < Capacity + 3; i++)
        {
            recorder.Record(new BridgeSendSample("sqs", "memory://out", Succeeded: true, 1, DateTime.UtcNow));
        }

        // The drops are counted in DroppedRecordCounters, process-wide; a server in another test may drain that
        // counter at any time, so the bounded queue is what this test pins.
        recorder.Reader.Count.ShouldBe(Capacity);
    }
}
