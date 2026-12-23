namespace Warp.Core.Data.Entities;

/// <summary>
/// One cluster-wide server task (<c>IServerTask.ClusterWide</c>): its schedule and its last run, shared by every
/// server. A server runs the task only while it holds the row's lease, taken by one statement for every
/// due task, so the cluster runs each task once per tick instead of every server attempting a lock.
/// The heartbeat, the one per-server task, has no row here or anywhere: <c>Server.LastHeartbeatTime</c> is its
/// record. The <see cref="ServerTask"/> table stays in the schema and is no longer read or written.
/// </summary>
public class ClusterTask
{
    /// <summary>The task's <c>IServerTask.Name</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Seconds between runs. Null disables the task (the dashboard can set it).</summary>
    public double? IntervalSeconds { get; set; }

    /// <summary>When the task is next due.</summary>
    public DateTime NextRunAt { get; set; }

    /// <summary>The current claim's expiry. A server holds the task until then; null when free.</summary>
    public DateTime? LeaseUntil { get; set; }

    /// <summary>The server holding the lease.</summary>
    public Guid? ClaimedBy { get; set; }

    /// <summary>When the current lease was taken.</summary>
    public DateTime? ClaimedAt { get; set; }

    /// <summary>A signal asked for a run while another server held the lease; the next claim runs it at once.</summary>
    public DateTime? RunRequestedAt { get; set; }

    public DateTime? LastRunAt { get; set; }

    public Guid? LastServerId { get; set; }

    public string? LastStatus { get; set; }

    public string? LastMessage { get; set; }

    public double? LastDurationMs { get; set; }
}
