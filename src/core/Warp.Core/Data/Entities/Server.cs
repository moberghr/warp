namespace Warp.Core.Data.Entities;

public class Server
{
    public required Guid Id { get; set; }

    public string ServerName { get; set; } = System.Environment.MachineName;

    /// <summary>Opt-in logical application name (<c>WarpConfiguration.ApplicationName</c>), stamped at registration. Null ⇒ feature off.</summary>
    public string? Application { get; set; }

    /// <summary>Opt-in self-reported build/assembly version, stamped at registration. Per-instance (mixed values during a rolling deploy).</summary>
    public string? Version { get; set; }

    /// <summary>Opt-in self-reported environment (prod/staging/…), stamped at registration.</summary>
    public string? Environment { get; set; }

    public required DateTime StartedTime { get; set; }

    public required DateTime LastHeartbeatTime { get; set; }

    public int ServiceCount { get; set; }

    /// <summary>
    /// How this server coordinates cluster-wide server tasks (<c>ServerCoordination</c>). Written, not read, by
    /// this version. 8.x and 9.x servers read it: to them a row without it is a server from before the lease.
    /// </summary>
    public int? CoordinationVersion { get; set; }

    public double? CpuUsagePercent { get; set; }

    /// <summary>
    /// The database clock minus this server's own clock in milliseconds, measured by its last heartbeat
    /// (#350). The server corrects for it; the dashboard shows it so a drifting clock gets fixed at the source.
    /// </summary>
    public double? ClockOffsetMs { get; set; }

    public long? MemoryWorkingSetBytes { get; set; }

    public DateTime? PausedAt { get; set; }
}
