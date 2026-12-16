namespace Warp.Core.Data;

/// <summary>
/// How a server coordinates cluster-wide server tasks, stamped on its <c>Server</c> row at registration.
/// Nothing in this version reads it. Keep writing it: 8.0 to 9.1 servers take a row without one for a 7.7 server,
/// and would fall back to 7.7's locks and clocks for as long as it exists (rule 6.23).
/// </summary>
internal static class ServerCoordination
{
    /// <summary>Cluster-wide tasks are claimed per tick with a lease on their <c>ClusterTask</c> row.</summary>
    public const int LeaseVersion = 1;
}
