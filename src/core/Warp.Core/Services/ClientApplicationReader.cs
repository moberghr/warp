using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// Reads the frontend applications of the Applications roster from the stored <see cref="ClientEventLog"/> rows
/// (§8.23/§8.27), never from options: the ingest keys are known only to the process that maps the ingest endpoint. Every
/// part of a statement is a bounded range on the <c>(Application, Timestamp, Type)</c> index: one row per application
/// name, then at most <see cref="LatestEventsRead"/> and <see cref="MaxCountedEvents"/> rows per application, so the cost
/// follows the number of frontends and not the number of stored events. <see cref="NamesPerStatement"/> applications share
/// one statement of each kind.
/// </summary>
internal static class ClientApplicationReader
{
    /// <summary>An application counts as live while an event was received within this window.</summary>
    internal static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(15);

    /// <summary>The window of the event and error counts.</summary>
    internal static readonly TimeSpan CountWindow = TimeSpan.FromHours(1);

    internal const int MaxCountedEvents = 10_000;

    internal const int MaxReleases = 5;

    /// <summary>The applications one statement covers.</summary>
    internal const int NamesPerStatement = 8;

    // The newest events by browser time, read for the last receive time and the releases. More than one, because a
    // browser's clock may be up to a day behind, which puts an event received just now below older ones.
    private const int LatestEventsRead = 1_000;

    /// <summary>Every application with stored client events, by its stored name.</summary>
    public static async Task<Dictionary<string, ClientApplicationModel>> GetAll(DbContext context, DateTime now, CancellationToken ct)
    {
        var result = new Dictionary<string, ClientApplicationModel>(StringComparer.Ordinal);

        foreach (var names in (await GetNames(context, ct)).Chunk(NamesPerStatement))
        {
            foreach (var client in await Read(context, names, now, MaxCountedEvents, ct))
            {
                result[client.Name] = client;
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
        var clients = await Read(context, [application], now, maxCountedEvents, ct);

        return clients.FirstOrDefault();
    }

    /// <summary>
    /// The name of every application with stored client events, one index seek each. A DISTINCT would read the whole index,
    /// and the clientevent-app aggregates never expire, so a removed key would stay on the roster forever.
    /// </summary>
    public static async Task<List<string>> GetNames(DbContext context, CancellationToken ct)
    {
        var names = new List<string>();
        int found;

        do
        {
            var next = await GetNextNames(context, names.LastOrDefault(), ct);
            names.AddRange(next);
            found = next.Count;
        }
        while (found == NamesPerStatement);

        return names;
    }

    /// <summary>
    /// The one of <paramref name="names"/> that is <paramref name="application"/>: the same spelling, else one that differs
    /// in case only, whatever the database's collation says.
    /// </summary>
    public static string? FindName(IEnumerable<string> names, string application)
    {
        var candidates = names
            .Where(x => string.Equals(x, application, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return candidates.Find(x => string.Equals(x, application, StringComparison.Ordinal))
            ?? candidates.Max(StringComparer.Ordinal);
    }

    /// <summary>
    /// The spelling an application's client events are stored under, or null when it has none: a caller may pass a process's
    /// spelling of the same name (§8.23), which the database may or may not find them by.
    /// </summary>
    public static async Task<string?> FindStoredName(DbContext context, string application, CancellationToken ct)
    {
        var stored = await context.Set<ClientEventLog>()
            .AsNoTracking()
            .Where(x => x.Application == application)
            .Select(x => x.Application)
            .Take(1)
            .ToListAsync(ct);

        return stored.FirstOrDefault() ?? FindName(await GetNames(context, ct), application);
    }

    private static async Task<List<ClientApplicationModel>> Read(DbContext context, string[] names, DateTime now, int maxCountedEvents, CancellationToken ct)
    {
        var countFrom = now - CountWindow;

        var latestRows = await names
            .Select((name, index) => context.Set<ClientEventLog>()
                .AsNoTracking()
                .Where(x => x.Application == name)
                .OrderByDescending(x => x.Timestamp)
                .Take(LatestEventsRead)
                .Select(x => new LatestRow { Index = index, Release = x.Release, ReceivedAt = x.ReceivedAt }))
            .Aggregate((x, y) => x.Concat(y))
            .ToListAsync(ct);
        var latest = latestRows.ToLookup(x => x.Index);

        // Two counts and not one grouped by type: each is cut at its own newest events.
        var countRows = await names
            .SelectMany((name, index) =>
            {
                var recent = context.Set<ClientEventLog>()
                    .AsNoTracking()
                    .Where(x => x.Application == name)
                    .Where(x => x.Timestamp >= countFrom);

                return new[]
                {
                    SelectCount(recent, index, isError: false, maxCountedEvents),
                    SelectCount(recent.Where(x => x.Type == ClientEventType.Error), index, isError: true, maxCountedEvents),
                };
            })
            .Aggregate((x, y) => x.Concat(y))
            .ToListAsync(ct);
        var counts = countRows.ToDictionary(x => (x.Index, x.IsError), x => x.Count);

        return
        [
            .. names
                .Select((x, i) => (Name: x, Index: i))
                .Where(x => latest.Contains(x.Index))
                .Select(x => Build(x.Name, [.. latest[x.Index]], counts.GetValueOrDefault((x.Index, false)), counts.GetValueOrDefault((x.Index, true)), now, maxCountedEvents)),
        ];
    }

    private static IQueryable<CountRow> SelectCount(IQueryable<ClientEventLog> events, int index, bool isError, int max)
        => events
            .Select(x => x.Timestamp)
            .Take(max + 1)
            .GroupBy(x => 1)
            .Select(x => new CountRow { Index = index, IsError = isError, Count = x.Count() });

    private static ClientApplicationModel Build(string name, List<LatestRow> latest, int eventCount, int errorCount, DateTime now, int maxCountedEvents)
    {
        var lastEventAt = latest.Max(x => x.ReceivedAt);

        // Grouped here: a database that ignores case would make 1.0-RC and 1.0-rc one release.
        var releases = latest
            .Where(x => !string.IsNullOrEmpty(x.Release))
            .GroupBy(x => x.Release!, StringComparer.Ordinal)
            .OrderByDescending(x => x.Max(y => y.ReceivedAt))
            .Select(x => x.Key)
            .Take(MaxReleases);

        return new ClientApplicationModel
        {
            Name = name,
            LastEventAt = lastEventAt,
            IsLive = lastEventAt > now - LiveWindow,
            LiveWindowSeconds = (int)LiveWindow.TotalSeconds,
            CountWindowSeconds = (int)CountWindow.TotalSeconds,
            EventCount = Math.Min(eventCount, maxCountedEvents),
            ErrorCount = Math.Min(errorCount, maxCountedEvents),
            CountsAreCapped = eventCount > maxCountedEvents,
            Releases = [.. releases],
        };
    }

    // The names after one, each found from the one before it. LINQ has no recursive query, so a statement finds a fixed
    // number of them. The DISTINCT over the single row keeps each step a subquery of its own: without it EF repeats the
    // seeks of all earlier steps in every step. Subqueries in a projection, against §5.2: a second statement per name is
    // what this avoids, and the tests run it on every provider.
    private static async Task<List<string>> GetNextNames(DbContext context, string? after, CancellationToken ct)
    {
        var events = context.Set<ClientEventLog>()
            .AsNoTracking()
            .Where(x => x.Application != null);
        var first = events;

#pragma warning disable CA1309 // Translated to SQL: the database compares in the column's collation, the order the index is in.
        if (after is not null)
        {
            first = first.Where(x => string.Compare(x.Application, after) > 0);
        }

        var rows = await first
            .OrderBy(x => x.Application)
            .Select(x => x.Application)
            .Take(1)
            .Select(x => new { A = x, B = events.Where(y => string.Compare(y.Application, x) > 0).Min(y => y.Application) })
            .Distinct()
            .Select(x => new { x.A, x.B, C = events.Where(y => string.Compare(y.Application, x.B) > 0).Min(y => y.Application) })
            .Distinct()
            .Select(x => new { x.A, x.B, x.C, D = events.Where(y => string.Compare(y.Application, x.C) > 0).Min(y => y.Application) })
            .Distinct()
            .Select(x => new { x.A, x.B, x.C, x.D, E = events.Where(y => string.Compare(y.Application, x.D) > 0).Min(y => y.Application) })
            .Distinct()
            .Select(x => new { x.A, x.B, x.C, x.D, x.E, F = events.Where(y => string.Compare(y.Application, x.E) > 0).Min(y => y.Application) })
            .Distinct()
            .Select(x => new { x.A, x.B, x.C, x.D, x.E, x.F, G = events.Where(y => string.Compare(y.Application, x.F) > 0).Min(y => y.Application) })
            .Distinct()
            .Select(x => new { x.A, x.B, x.C, x.D, x.E, x.F, x.G, H = events.Where(y => string.Compare(y.Application, x.G) > 0).Min(y => y.Application) })
            .ToListAsync(ct);
#pragma warning restore CA1309

        return
        [
            .. rows
                .SelectMany(x => new[] { x.A, x.B, x.C, x.D, x.E, x.F, x.G, x.H })
                .Where(x => x is not null)
                .Select(x => x!),
        ];
    }

    private sealed class LatestRow
    {
        public int Index { get; init; }

        public string? Release { get; init; }

        public DateTime ReceivedAt { get; init; }
    }

    private sealed class CountRow
    {
        public int Index { get; init; }

        public bool IsError { get; init; }

        public int Count { get; init; }
    }
}
