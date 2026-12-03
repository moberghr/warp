namespace Warp.Core.Models;

/// <summary>One registered bridge listener on the dashboard's Listeners page (#441). Broker-neutral.</summary>
public sealed class BridgeListenerModel
{
    /// <summary>The listener's background-service name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The broker kind (e.g. <c>sqs</c>).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The broker address the listener receives from.</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>The Warp queue its jobs go to (null: the default queue).</summary>
    public string? Queue { get; set; }

    /// <summary><c>running</c>, <c>failing</c> or <c>stopped</c>: see <see cref="BridgeListenerStates"/>.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Servers running the listener now.</summary>
    public int Instances { get; set; }

    /// <summary>When a server last started or re-registered the listener (hourly while it runs); null when only this process knows it.</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>When a receive last returned messages, on any server.</summary>
    public DateTime? LastReceiveAt { get; set; }

    /// <summary>When a receive last failed, on any server.</summary>
    public DateTime? LastErrorAt { get; set; }

    /// <summary>Messages turned into jobs, ever.</summary>
    public long Received { get; set; }

    /// <summary>Messages dropped as already received (the inbox), ever.</summary>
    public long Duplicates { get; set; }

    /// <summary>Messages no mapper could map, left at the broker for its redrive, ever.</summary>
    public long Unmapped { get; set; }
}

/// <summary>The values of <see cref="BridgeListenerModel.State"/>.</summary>
public static class BridgeListenerStates
{
    /// <summary>At least one server runs it, and no receive has failed since the last one that worked (or within <see cref="FailingWindow"/>).</summary>
    public const string Running = "running";

    /// <summary>A server's instance faulted or is restarting, or the latest receive failed within <see cref="FailingWindow"/>.</summary>
    public const string Failing = "failing";

    /// <summary>No server runs it now.</summary>
    public const string Stopped = "stopped";

    /// <summary>A listener no server has run for this long drops off the page (unless this process registers it).</summary>
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(7);

    /// <summary>How recent a failed receive must be to make the listener <see cref="Failing"/>.</summary>
    public static readonly TimeSpan FailingWindow = TimeSpan.FromMinutes(5);
}
