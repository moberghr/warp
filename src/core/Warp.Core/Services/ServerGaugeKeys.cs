using System.Security.Cryptography;
using System.Text;

namespace Warp.Core.Services;

/// <summary>
/// <see cref="Data.Entities.Statistic"/> keys a server overwrites with a reading of its own (a gauge, never a count),
/// one row per server. The heartbeat writes them; the dashboard reads only the rows of servers that are still
/// registered, and the server's row goes when the server's does.
/// </summary>
internal static class ServerGaugeKeys
{
    public const string Prefix = "serverstate:";

    // The key column is the primary key: SQL Server gives a string key 450 characters.
    internal const int MaxKeyLength = 450;

    private const string UnhandledTypeSegment = "unhandled-type:";

    /// <summary>How many job handlers the server is running, as of its last heartbeat (#560).</summary>
    public static string RunningJobs(Guid serverId) => $"{Prefix}running-jobs:{serverId:N}";

    /// <summary>The start of every <see cref="UnhandledType"/> key of one server.</summary>
    public static string UnhandledTypes(Guid serverId) => $"{Prefix}{UnhandledTypeSegment}{serverId:N}:";

    /// <summary>
    /// A job type the server found unfinished jobs of at its start and cannot run (#558); the value is how many jobs.
    /// A name too long for the key is cut and ends in a hash of the whole name, so two long names stay two rows.
    /// </summary>
    public static string UnhandledType(Guid serverId, UnhandledTypeProblem problem, string name)
    {
        var start = $"{UnhandledTypes(serverId)}{Code(problem)}:";
        var key = start + name;
        if (key.Length <= MaxKeyLength)
        {
            return key;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0, 4);

        return $"{start}{name[..(MaxKeyLength - start.Length - hash.Length - 1)]}~{hash}";
    }

    /// <summary>
    /// The value of an <see cref="UnhandledType"/> row: the job count, negative when it is a lower bound (the server's
    /// bounded read stopped before it had seen every job of the type).
    /// </summary>
    public static long UnhandledJobs(long jobs, bool atLeast) => atLeast ? -jobs : jobs;

    /// <summary>Reads an <see cref="UnhandledJobs"/> value back.</summary>
    public static (long Jobs, bool AtLeast) ReadUnhandledJobs(long value) => value < 0 ? (-value, true) : (value, false);

    /// <summary>Reads an <see cref="UnhandledType"/> key back; false for any other key.</summary>
    public static bool TryReadUnhandledType(string key, out Guid serverId, out UnhandledTypeProblem problem, out string name)
    {
        serverId = Guid.Empty;
        problem = default;
        name = string.Empty;
        var start = Prefix.Length + UnhandledTypeSegment.Length;

        // {serverId:N}:{code}:{name}
        if (!key.StartsWith(Prefix + UnhandledTypeSegment, StringComparison.Ordinal)
            || key.Length < start + 32 + 4
            || key[start + 32] != ':'
            || key[start + 34] != ':'
            || !Guid.TryParseExact(key.AsSpan(start, 32), "N", out serverId))
        {
            return false;
        }

        problem = key[start + 33] switch
        {
            't' => UnhandledTypeProblem.TypeNotFound,
            'n' => UnhandledTypeProblem.NoHandler,
            'h' => UnhandledTypeProblem.HandlerNotFound,
            _ => default,
        };
        name = key[(start + 35)..];

        return problem != default && name.Length > 0;
    }

    private static char Code(UnhandledTypeProblem problem) => problem switch
    {
        UnhandledTypeProblem.TypeNotFound => 't',
        UnhandledTypeProblem.NoHandler => 'n',
        UnhandledTypeProblem.HandlerNotFound => 'h',
        _ => throw new ArgumentOutOfRangeException(nameof(problem), problem, null),
    };
}
