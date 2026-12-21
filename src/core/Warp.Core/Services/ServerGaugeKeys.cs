namespace Warp.Core.Services;

/// <summary>
/// <see cref="Data.Entities.Statistic"/> keys a server overwrites with a reading of its own (a gauge, never a count),
/// one row per server. The heartbeat writes them; the dashboard reads only the rows of servers that are still
/// registered, and the server's row goes when the server's does.
/// </summary>
internal static class ServerGaugeKeys
{
    public const string Prefix = "serverstate:";

    /// <summary>How many job handlers the server is running, as of its last heartbeat (#560).</summary>
    public static string RunningJobs(Guid serverId) => $"{Prefix}running-jobs:{serverId:N}";
}
