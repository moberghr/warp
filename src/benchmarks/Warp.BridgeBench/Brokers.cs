using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Warp.Core.Bridging;

namespace Warp.BridgeBench;

/// <summary>
/// The control: a broker with no network and no latency. Receive takes up to <c>maxMessages</c> from a prefilled
/// in-process queue, acknowledge and send do nothing. What the listener and the send job cost on top of it is Warp's
/// own work (mapping, staging, the database), so a run against it is Warp's ceiling without the emulator.
/// </summary>
public sealed class MemoryBroker : IBridgeBroker
{
    public const string Kind = "mem";

    private readonly ConcurrentQueue<BridgeReceivedMessage> _queue = new();
    private long _sent;

    public long Sent => Interlocked.Read(ref _sent);

    public BridgeEndpoint Describe(string address) => new(Kind, address, address[(address.LastIndexOf('/') + 1)..]);

    /// <summary>The messages a Warp sender would write: the type attribute, warp-message-id and traceparent.</summary>
    public void Fill(int count)
    {
        var now = DateTime.UtcNow;
        for (var i = 0; i < count; i++)
        {
            var senderJobId = Guid.NewGuid().ToString();
            _queue.Enqueue(new BridgeReceivedMessage
            {
                MessageId = Guid.NewGuid().ToString(),
                Body = Messages.Body(i),
                Attributes = Messages.Attributes(senderJobId),
                AcknowledgeToken = senderJobId,
                SentAt = now,
                DeliveryAttempt = 1,
            });
        }
    }

    public async Task<IReadOnlyList<BridgeReceivedMessage>> ReceiveAsync(string address, int maxMessages, CancellationToken ct)
    {
        var batch = new List<BridgeReceivedMessage>(maxMessages);
        while (batch.Count < maxMessages && _queue.TryDequeue(out var message))
        {
            batch.Add(message);
        }

        if (batch.Count == 0)
        {
            // Empty: stand in for a long poll so a drained queue is not a tight loop. Outside every measured window.
            await Task.Delay(50, ct);
        }

        return batch;
    }

    public Task<IReadOnlyList<BridgeAcknowledgeFailure>> AcknowledgeAsync(string address, IReadOnlyList<BridgeReceivedMessage> messages, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BridgeAcknowledgeFailure>>([]);

    public Task<BridgeSendResult> SendAsync(string address, BridgeOutgoingMessage message, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _sent);

        return Task.FromResult(new BridgeSendResult(id.ToString(CultureInfo.InvariantCulture)));
    }
}

/// <summary>
/// Wraps the broker a listener or send job uses and times each call: receive, acknowledge, send, and per batch the
/// gap from the receive returning to its acknowledge starting, which is the listener's own work (map, stage, save,
/// wake). The gap is matched by the batch's first acknowledge token, so concurrent listeners do not mix.
/// </summary>
public sealed class TimingBroker(IBridgeBroker inner) : IBridgeBroker
{
    private readonly ConcurrentDictionary<string, long> _receivedAt = new(StringComparer.Ordinal);
    private long _acknowledgedAt;

    public BrokerTimes Times { get; } = new();

    public bool CanReceive => inner.CanReceive;

    public BridgeEndpoint Describe(string address) => inner.Describe(address);

    public async Task<IReadOnlyList<BridgeReceivedMessage>> ReceiveAsync(string address, int maxMessages, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();

        // From the last acknowledge to this receive: the listener's bookkeeping between batches. Meaningful with one
        // listener only (several interleave).
        var acknowledgedAt = Interlocked.Exchange(ref _acknowledgedAt, 0);
        if (acknowledgedAt > 0)
        {
            Times.AddBetween(started - acknowledgedAt);
        }

        var messages = await inner.ReceiveAsync(address, maxMessages, ct);
        var ended = Stopwatch.GetTimestamp();
        if (messages.Count > 0)
        {
            Times.AddReceive(messages.Count, ended - started);
            _receivedAt[messages[0].AcknowledgeToken] = ended;
        }
        else
        {
            Times.AddEmptyReceive(ended - started);
        }

        return messages;
    }

    public async Task<IReadOnlyList<BridgeAcknowledgeFailure>> AcknowledgeAsync(string address, IReadOnlyList<BridgeReceivedMessage> messages, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        if (messages.Count > 0 && _receivedAt.TryRemove(messages[0].AcknowledgeToken, out var receivedAt))
        {
            Times.AddGap(started - receivedAt);
        }

        var failures = await inner.AcknowledgeAsync(address, messages, ct);
        var ended = Stopwatch.GetTimestamp();
        Times.AddAcknowledge(ended - started);
        Interlocked.Exchange(ref _acknowledgedAt, ended);

        return failures;
    }

    public async Task<BridgeSendResult> SendAsync(string address, BridgeOutgoingMessage message, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await inner.SendAsync(address, message, ct);
        Times.AddSend(Stopwatch.GetTimestamp() - started);

        return result;
    }

    public Task<BridgeQueueDepth?> GetDepthAsync(string address, CancellationToken ct) => inner.GetDepthAsync(address, ct);
}

/// <summary>Stopwatch ticks per broker call kind, reset at the start of a measured window.</summary>
public sealed class BrokerTimes
{
    private long _receives;
    private long _received;
    private long _receiveTicks;
    private long _emptyReceives;
    private long _emptyReceiveTicks;
    private long _acknowledges;
    private long _acknowledgeTicks;
    private long _gaps;
    private long _gapTicks;
    private long _sends;
    private long _sendTicks;
    private long _betweenTicks;

    public void Reset()
    {
        Interlocked.Exchange(ref _receives, 0);
        Interlocked.Exchange(ref _received, 0);
        Interlocked.Exchange(ref _receiveTicks, 0);
        Interlocked.Exchange(ref _emptyReceives, 0);
        Interlocked.Exchange(ref _emptyReceiveTicks, 0);
        Interlocked.Exchange(ref _acknowledges, 0);
        Interlocked.Exchange(ref _acknowledgeTicks, 0);
        Interlocked.Exchange(ref _gaps, 0);
        Interlocked.Exchange(ref _gapTicks, 0);
        Interlocked.Exchange(ref _sends, 0);
        Interlocked.Exchange(ref _sendTicks, 0);
        Interlocked.Exchange(ref _betweenTicks, 0);
    }

    public void AddBetween(long ticks) => Interlocked.Add(ref _betweenTicks, ticks);

    public void AddReceive(int count, long ticks)
    {
        Interlocked.Increment(ref _receives);
        Interlocked.Add(ref _received, count);
        Interlocked.Add(ref _receiveTicks, ticks);
    }

    public void AddEmptyReceive(long ticks)
    {
        Interlocked.Increment(ref _emptyReceives);
        Interlocked.Add(ref _emptyReceiveTicks, ticks);
    }

    public void AddAcknowledge(long ticks)
    {
        Interlocked.Increment(ref _acknowledges);
        Interlocked.Add(ref _acknowledgeTicks, ticks);
    }

    public void AddGap(long ticks)
    {
        Interlocked.Increment(ref _gaps);
        Interlocked.Add(ref _gapTicks, ticks);
    }

    public void AddSend(long ticks)
    {
        Interlocked.Increment(ref _sends);
        Interlocked.Add(ref _sendTicks, ticks);
    }

    public BrokerSnapshot Snapshot() => new(
        Interlocked.Read(ref _receives),
        Interlocked.Read(ref _received),
        Ms(_receiveTicks),
        Interlocked.Read(ref _emptyReceives),
        Ms(_emptyReceiveTicks),
        Interlocked.Read(ref _acknowledges),
        Ms(_acknowledgeTicks),
        Interlocked.Read(ref _gaps),
        Ms(_gapTicks),
        Interlocked.Read(ref _sends),
        Ms(_sendTicks),
        Ms(_betweenTicks));

    private static double Ms(long ticks) => Interlocked.Read(ref ticks) * 1000.0 / Stopwatch.Frequency;
}

public sealed record BrokerSnapshot(
    long Receives,
    long Received,
    double ReceiveMs,
    long EmptyReceives,
    double EmptyReceiveMs,
    long Acknowledges,
    double AcknowledgeMs,
    long Gaps,
    double GapMs,
    long Sends,
    double SendMs,
    double BetweenMs);

/// <summary>The message body and attributes every arm uses, as a Warp sender writes them.</summary>
public static class Messages
{
    public static string Body(int index) =>
        string.Create(CultureInfo.InvariantCulture, $$"""{"index":{{index}},"payload":"{{Payloads.Body}}"}""");

    public static Dictionary<string, string> Attributes(string senderJobId) => new(StringComparer.Ordinal)
    {
        [BridgeAttributeNames.DefaultType] = nameof(BenchEvent),
        [BridgeAttributeNames.WarpMessageId] = senderJobId,
        [BridgeAttributeNames.TraceParent] = $"00-{Guid.NewGuid():N}-{Guid.NewGuid().ToString("N")[..16]}-01",
    };
}
