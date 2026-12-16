using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// Reads the frontend applications of the Applications roster from the stored <see cref="ClientEventLog"/> rows
/// (§8.23/§8.27), never from options: the ingest keys are known only to the process that maps the ingest endpoint. Every
/// statement is a bounded range on the <c>(Application, Timestamp)</c> index: one row per application name, then at most
/// <see cref="LatestEventsRead"/> and <see cref="MaxCountedEvents"/> rows per application, so the cost follows the number
/// of ingest keys and not the number of stored events.
/// </summary>
internal static class ClientApplicationReader
{
    /// <summary>An application counts as live while an event was received within this window.</summary>
    internal static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(15);

    /// <summary>The window of the event and error counts.</summary>
    internal static readonly TimeSpan CountWindow = TimeSpan.FromHours(1);

    internal const int MaxCountedEvents = 10_000;

    internal const int MaxReleases = 5;

    // The newest events by browser time, read for the last receive time and the releases. More than one, because a
    // browser's clock may be up to a day behind, which puts an event received just now below older ones.
    private const int LatestEventsRead = 1_000;

    /// <summary>Every application with stored client events, by name.</summary>
    public static async Task<Dictionary<string, ClientApplicationModel>> GetAll(DbContext context, DateTime now, CancellationToken ct)
    {
        var result = new Dictionary<string, ClientApplicationModel>(StringComparer.Ordinal);

        for (var name = await NextApplication(context, after: null, ct); name is not null; name = await NextApplication(context, name, ct))
        {
            var client = await Get(context, name, now, ct);
            if (client is not null)
            {
                result[name] = client;
            }
        }

        return result;
    }

    /// <summary>One application's client side, or null when no client event of it is stored.</summary>
    public static async Task<ClientApplicationModel?> Get(
        DbContext context,
        string application,
        DateTime now,
        CancellationToken ct,
        int maxCountedEvents = MaxCountedEvents)
    {
        // One extra group, for the events that carry no release.
        var latest = await context.Set<ClientEventLog>()
            .AsNoTracking()
            .Where(x => x.Application == application)
            .OrderByDescending(x => x.Timestamp)
            .Select(x => new { x.Release, x.ReceivedAt })
            .Take(LatestEventsRead)
            .GroupBy(x => x.Release)
            .Select(x => new { Release = x.Key, LastReceivedAt = x.Max(y => y.ReceivedAt) })
            .OrderByDescending(x => x.LastReceivedAt)
            .Take(MaxReleases + 1)
            .ToListAsync(ct);

        if (latest.Count == 0)
        {
            return null;
        }

        var countFrom = now - CountWindow;
        var recent = context.Set<ClientEventLog>()
            .AsNoTracking()
            .Where(x => x.Application == application)
            .Where(x => x.Timestamp >= countFrom);

        // Two counts and not one grouped by type: the index alone answers the first, and the second looks up only errors.
        var eventCount = await recent
            .Select(x => x.Timestamp)
            .Take(maxCountedEvents + 1)
            .CountAsync(ct);
        var errorCount = await recent
            .Where(x => x.Type == ClientEventType.Error)
            .Select(x => x.Timestamp)
            .Take(maxCountedEvents + 1)
            .CountAsync(ct);
        var lastEventAt = latest[0].LastReceivedAt;

        return new ClientApplicationModel
        {
            LastEventAt = lastEventAt,
            IsLive = lastEventAt > now - LiveWindow,
            LiveWindowSeconds = (int)LiveWindow.TotalSeconds,
            CountWindowSeconds = (int)CountWindow.TotalSeconds,
            EventCount = Math.Min(eventCount, maxCountedEvents),
            ErrorCount = Math.Min(errorCount, maxCountedEvents),
            CountsAreCapped = eventCount > maxCountedEvents,
            Releases =
            [
                .. latest
                    .Where(x => !string.IsNullOrEmpty(x.Release))
                    .Select(x => x.Release!)
                    .Take(MaxReleases),
            ],
        };
    }

    // The next name in the database's own order: one index seek per application. A DISTINCT would read the whole index,
    // and the clientevent-app aggregates never expire, so a removed key would stay on the roster forever.
    private static async Task<string?> NextApplication(DbContext context, string? after, CancellationToken ct)
    {
        var query = context.Set<ClientEventLog>()
            .AsNoTracking()
            .Where(x => x.Application != null);

        if (after is not null)
        {
#pragma warning disable CA1309 // Translated to SQL: the database compares in the column's collation, the order the index is in.
            query = query.Where(x => string.Compare(x.Application, after) > 0);
#pragma warning restore CA1309
        }

        return await query
            .OrderBy(x => x.Application)
            .Select(x => x.Application)
            .FirstOrDefaultAsync(ct);
    }
}
