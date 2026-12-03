using System.Security.Cryptography;

namespace Warp.Core.Data;

/// <summary>
/// Ids for the rows Warp writes in volume: jobs, their log rows and the call logs.
/// <para>
/// Time-ordered (UUID version 7), not random. A random id lands each insert on a random page of the
/// primary-key index, so a busy table touches and rewrites pages all over it; an id that starts with
/// its creation time keeps inserts on the newest pages. They are still plain <see cref="Guid"/>
/// values, unique without coordination, and old and new ids mix freely in one table.
/// </para>
/// <para>
/// The ordering benefit is PostgreSQL's. SQL Server compares a uniqueidentifier by its last bytes
/// first, so there these behave like the random ids they replace, no better and no worse.
/// </para>
/// <para>
/// The layout is <see cref="Guid.CreateVersion7()"/>'s: 48 bits of Unix milliseconds, the version 7 nibble,
/// the RFC 9562 variant, the rest random. The random bytes come from the cryptographic generator in blocks
/// per thread: <see cref="Guid.CreateVersion7()"/> asks the OS for 16 bytes on every call, and a job's log rows
/// made that a system call or two per job on a worker profile.
/// </para>
/// </summary>
internal static class WarpId
{
    // Ten random bytes per id; a block serves 409 ids before the next fill.
    private const int RandomBytesPerId = 10;
    private const int BlockSize = 4096;

    [ThreadStatic]
    private static byte[]? _block;

    [ThreadStatic]
    private static int _offset;

    public static Guid Next() => Next(TimeProvider.System.GetUtcNow());

    internal static Guid Next(DateTimeOffset timestamp)
    {
        var milliseconds = timestamp.ToUnixTimeMilliseconds();
        if (milliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timestamp), timestamp, "A version 7 id cannot hold a time before 1970.");
        }

        var block = _block;
        var offset = _offset;
        if (block is null || offset > BlockSize - RandomBytesPerId)
        {
            if (block is null)
            {
                block = new byte[BlockSize];
                _block = block;
            }

            RandomNumberGenerator.Fill(block);
            offset = 0;
        }

        var random = block.AsSpan(offset, RandomBytesPerId);
        _offset = offset + RandomBytesPerId;

        // Field for field what Guid.CreateVersion7 writes over a random Guid: time in a and b, the version in
        // the top nibble of c, the variant in the top two bits of d.
        return new Guid(
            (int)(milliseconds >> 16),
            (short)milliseconds,
            (short)((BitConverter.ToUInt16(random) & 0x0FFF) | 0x7000),
            (byte)((random[2] & 0x3F) | 0x80),
            random[3],
            random[4],
            random[5],
            random[6],
            random[7],
            random[8],
            random[9]);
    }
}
