using Warp.Core.Bridging;

namespace Warp.Tests.Bridging;

// An in-memory broker for Core's bridge tests. A received message stays in flight until acknowledged, and
// RedeliverUnacknowledged hands an in-flight message out again on the next receive, as after a lost acknowledgement.
internal sealed class InMemoryBridgeBroker : IBridgeBroker
{
    public const string Kind = "memory";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Entry>> _queues = new(StringComparer.Ordinal);
    private int _sequence;
    private int _receiveCalls;

    public bool RedeliverUnacknowledged { get; set; }

    public bool DropAcknowledgements { get; set; }

    public Exception? ReceiveException { get; set; }

    // When set, ReceiveException is thrown this many times, then receives succeed again.
    public int? ReceiveFailuresLeft { get; set; }

    public int ReceiveCalls => Volatile.Read(ref _receiveCalls);

    // Released after each acknowledge, so a test driving the listener loop knows a batch was committed.
    public SemaphoreSlim Acknowledged { get; } = new(0);

    public Exception? AcknowledgeException { get; set; }

    public Exception? SendException { get; set; }

    // GetDepthAsync: null = not supported (the default), else this reading; DepthException makes it throw.
    public BridgeQueueDepth? Depth { get; set; }

    public Exception? DepthException { get; set; }

    public int DepthReads { get; private set; }

    public Func<BridgeReceivedMessage, BridgeAcknowledgeFailure?>? FailAcknowledge { get; set; }

    public List<(string Address, BridgeOutgoingMessage Message)> Sent { get; } = [];

    public BridgeEndpoint Describe(string address) => new(Kind, address, address[(address.LastIndexOf('/') + 1)..]);

    public string Add(string address, string body, Dictionary<string, string>? attributes = null, string? traceParent = null, DateTime? sentAt = null)
    {
        lock (_gate)
        {
            var id = $"m-{++_sequence}";
            Queue(address).Add(new Entry(id, body, attributes ?? [], traceParent, sentAt));

            return id;
        }
    }

    public int Count(string address)
    {
        lock (_gate)
        {
            return Queue(address).Count;
        }
    }

    public Task<IReadOnlyList<BridgeReceivedMessage>> ReceiveAsync(string address, int maxMessages, CancellationToken ct)
    {
        Interlocked.Increment(ref _receiveCalls);
        if (ReceiveException is { } exception && ReceiveFailuresLeft is not 0)
        {
            if (ReceiveFailuresLeft is { } left)
            {
                ReceiveFailuresLeft = left - 1;
            }

            throw exception;
        }

        lock (_gate)
        {
            var received = Queue(address)
                .Where(x => RedeliverUnacknowledged || !x.InFlight)
                .Take(maxMessages)
                .ToList();
            foreach (var entry in received)
            {
                entry.InFlight = true;
                entry.Attempts++;
            }

            IReadOnlyList<BridgeReceivedMessage> messages = [.. received.Select(x => x.ToMessage())];

            return Task.FromResult(messages);
        }
    }

    public Task<IReadOnlyList<BridgeAcknowledgeFailure>> AcknowledgeAsync(string address, IReadOnlyList<BridgeReceivedMessage> messages, CancellationToken ct)
    {
        if (AcknowledgeException is { } exception)
        {
            throw exception;
        }

        var failures = new List<BridgeAcknowledgeFailure>();
        lock (_gate)
        {
            foreach (var message in messages)
            {
                if (FailAcknowledge?.Invoke(message) is { } failure)
                {
                    failures.Add(failure);
                    continue;
                }

                if (!DropAcknowledgements)
                {
                    Queue(address).RemoveAll(x => string.Equals(x.Token, message.AcknowledgeToken, StringComparison.Ordinal));
                }
            }
        }

        Acknowledged.Release();

        return Task.FromResult<IReadOnlyList<BridgeAcknowledgeFailure>>(failures);
    }

    public Task<BridgeQueueDepth?> GetDepthAsync(string address, CancellationToken ct)
    {
        DepthReads++;

        return DepthException is { } exception ? Task.FromException<BridgeQueueDepth?>(exception) : Task.FromResult(Depth);
    }

    public Task<BridgeSendResult> SendAsync(string address, BridgeOutgoingMessage message, CancellationToken ct)
    {
        if (SendException is { } exception)
        {
            throw exception;
        }

        lock (_gate)
        {
            Sent.Add((address, message));

            return Task.FromResult(new BridgeSendResult($"sent-{Sent.Count}"));
        }
    }

    private List<Entry> Queue(string address)
    {
        if (!_queues.TryGetValue(address, out var queue))
        {
            queue = [];
            _queues[address] = queue;
        }

        return queue;
    }

    private sealed class Entry(string id, string body, Dictionary<string, string> attributes, string? traceParent, DateTime? sentAt)
    {
        public string Token { get; } = $"token-{id}";

        public bool InFlight { get; set; }

        public int Attempts { get; set; }

        public BridgeReceivedMessage ToMessage() =>
            new()
            {
                MessageId = id,
                Body = body,
                Attributes = attributes,
                AcknowledgeToken = Token,
                SentAt = sentAt,
                DeliveryAttempt = Attempts,
                TraceParent = traceParent,
            };
    }
}
