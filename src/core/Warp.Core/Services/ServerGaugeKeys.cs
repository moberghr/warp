using System.Security.Cryptography;
using System.Text;
using Warp.Core.Enums;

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
    private const char CutMark = '~';
    private const int HashBytes = 4;

    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789ABCDEF");

    /// <summary>How many job handlers the server is running, as of its last heartbeat (#560).</summary>
    public static string RunningJobs(Guid serverId) => $"{Prefix}running-jobs:{serverId:N}";

    /// <summary>The start of every <see cref="UnhandledType"/> key of one server.</summary>
    public static string UnhandledTypes(Guid serverId) => $"{Prefix}{UnhandledTypeSegment}{serverId:N}:";

    /// <summary>
    /// A job type the server found unfinished jobs of at its start and cannot run (#558); the value is how many jobs.
    /// The kind (job or message) and the problem are one character each. A name too long for the key is cut and ends
    /// in a hash of the whole name, so two long names stay two rows.
    /// </summary>
    public static string UnhandledType(Guid serverId, UnhandledTypeProblem problem, string name, JobKind kind = JobKind.Job)
    {
        var start = $"{UnhandledTypes(serverId)}{KindCode(kind)}{Code(problem)}:";
        var key = start + name;
        if (key.Length <= MaxKeyLength)
        {
            return key;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0, HashBytes);

        return $"{start}{name[..(MaxKeyLength - start.Length - (HashBytes * 2) - 1)]}{CutMark}{hash}";
    }

    /// <summary>
    /// The value of an <see cref="UnhandledType"/> row: the job count, negative when it is a lower bound (the server's
    /// bounded read stopped before it had seen every job of the type).
    /// </summary>
    public static long UnhandledJobs(long jobs, bool atLeast) => atLeast ? -jobs : jobs;

    /// <summary>Reads an <see cref="UnhandledJobs"/> value back.</summary>
    public static (long Jobs, bool AtLeast) ReadUnhandledJobs(long value) => value < 0 ? (-value, true) : (value, false);

    /// <summary>Reads an <see cref="UnhandledType"/> key back; false for any other key.</summary>
    public static bool TryReadUnhandledType(string key, out UnhandledTypeKey read)
    {
        read = default;
        var start = Prefix.Length + UnhandledTypeSegment.Length;

        // {serverId:N}:{kind}{code}:{name}
        if (!key.StartsWith(Prefix + UnhandledTypeSegment, StringComparison.Ordinal)
            || key.Length < start + 32 + 5
            || key[start + 32] != ':'
            || key[start + 35] != ':'
            || !Guid.TryParseExact(key.AsSpan(start, 32), "N", out var serverId))
        {
            return false;
        }

        JobKind? kind = key[start + 33] switch
        {
            'j' => JobKind.Job,
            'm' => JobKind.Message,
            _ => null,
        };
        UnhandledTypeProblem? problem = key[start + 34] switch
        {
            't' => UnhandledTypeProblem.TypeNotFound,
            'n' => UnhandledTypeProblem.NoHandler,
            'h' => UnhandledTypeProblem.HandlerNotFound,
            _ => null,
        };
        var name = key[(start + 36)..];
        if (kind == null || problem == null || name.Length == 0)
        {
            return false;
        }

        read = new UnhandledTypeKey(serverId, kind.Value, problem.Value, name, IsCut(key));

        return true;
    }

    // Only a cut key fills the column exactly and ends in the mark and hash; a type name never holds the mark.
    private static bool IsCut(string key)
    {
        var mark = key.Length - (HashBytes * 2) - 1;

        return key.Length == MaxKeyLength
            && key[mark] == CutMark
            && !key.AsSpan(mark + 1).ContainsAnyExcept(HexDigits);
    }

    private static char KindCode(JobKind kind) => kind switch
    {
        JobKind.Job => 'j',
        JobKind.Message => 'm',
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static char Code(UnhandledTypeProblem problem) => problem switch
    {
        UnhandledTypeProblem.TypeNotFound => 't',
        UnhandledTypeProblem.NoHandler => 'n',
        UnhandledTypeProblem.HandlerNotFound => 'h',
        _ => throw new ArgumentOutOfRangeException(nameof(problem), problem, null),
    };
}
