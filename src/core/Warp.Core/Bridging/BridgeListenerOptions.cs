using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

/// <summary>One inbound listener. A broker package may derive from it to add its own receive settings.</summary>
public class BridgeListenerOptions
{
    /// <summary>Initializes a new instance of the <see cref="BridgeListenerOptions"/> class.</summary>
    public BridgeListenerOptions(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);

        Address = address;
    }

    /// <summary>The broker address the listener receives from.</summary>
    public string Address { get; }

    /// <summary>The Warp queue the jobs go to (null: the default queue).</summary>
    public string? Queue { get; set; }

    /// <summary>Turns each message into a job. Required.</summary>
    public IBridgeMessageMapper? Mapper { get; set; }

    /// <summary>
    /// Every message on this queue is a <typeparamref name="T"/>: shorthand for
    /// <c>Mapper = BridgeMappers.OneType&lt;T&gt;()</c>, for a queue that carries one kind of message.
    /// </summary>
    public void Receive<T>()
        where T : class, IJob =>
        Mapper = BridgeMappers.OneType<T>();

    /// <summary>Background-service name, shown in the dashboard; defaults to <c>{kind}:{endpoint name}</c>.</summary>
    public string? Name { get; set; }

    /// <summary>Messages per receive. Default 10.</summary>
    public int MaxMessages { get; set; } = 10;

    /// <summary>Pause after a failed receive before the next one. Default 5 seconds.</summary>
    public TimeSpan ErrorDelay { get; set; } = TimeSpan.FromSeconds(5);

    internal Action<BridgeInboundMessage, IDictionary<string, object>>? MetadataHook { get; private set; }

    /// <summary>Adds job metadata from each mapped message (a tenant, for example), after the source facts.</summary>
    public void Metadata(Action<BridgeInboundMessage, IDictionary<string, object>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        MetadataHook = configure;
    }

    internal void Validate(string name)
    {
        if (Mapper is null)
        {
            throw new InvalidOperationException($"Bridge listener '{name}' needs a Mapper.");
        }

        if (MaxMessages < 1)
        {
            throw new InvalidOperationException($"Bridge listener '{name}': MaxMessages must be at least 1.");
        }

        if (ErrorDelay <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"Bridge listener '{name}': ErrorDelay must be greater than zero (was {ErrorDelay}); zero would retry a failing receive in a tight loop.");
        }
    }
}
