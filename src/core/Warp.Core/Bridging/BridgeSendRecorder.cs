using System.Threading.Channels;
using Warp.Core.Buffering;
using Warp.Core.Logging;

namespace Warp.Core.Bridging;

// The send handler's side of the Queues page: an in-memory add that never waits (§2.19). A send costs no database
// write of its own; BridgeSendStatsFlusher writes the counters in batches. A full queue drops the sample and counts the
// drop (§8.32): the page loses a count, never a send.
internal sealed class BridgeSendRecorder
{
    private const int Capacity = 10_000;

    private readonly DrainQueue<BridgeSendSample> _queue = new(Capacity);

    public ChannelReader<BridgeSendSample> Reader => _queue.Reader;

    // False when the sample was dropped (and counted as a drop); the send handler ignores it.
    public bool Record(BridgeSendSample sample)
    {
        if (_queue.TryAdd(sample))
        {
            return true;
        }

        DroppedRecordCounters.Track(DropPipeline.Bridge, 1);

        return false;
    }

    public void Complete() => _queue.Complete();
}
