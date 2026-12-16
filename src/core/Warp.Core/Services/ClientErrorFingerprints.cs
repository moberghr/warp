using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;

namespace Warp.Core.Services;

/// <summary>
/// The issues of browser errors stored before <see cref="ClientEventLog.Fingerprint"/> existed (§8.27), worked out with
/// the aggregator's own function. Such rows age out with <c>ClientEventLogRetention</c>.
/// </summary>
internal static class ClientErrorFingerprints
{
    /// <summary>The most errors worked out in one read: each needs its wide columns.</summary>
    internal const int MaxRecomputed = 1_000;

    // Ingest keeps a browser's time when it is at most a day before and five minutes after the receive time.
    private static readonly TimeSpan MaxClockSpread = TimeSpan.FromDays(1) + TimeSpan.FromMinutes(5);

    /// <summary>The issue of each of the application's newest errors stored without one, by event id.</summary>
    public static async Task<Dictionary<Guid, string>> LoadMissingAsync(DbContext context, string application, List<string> inAppDenylist, CancellationToken ct)
    {
        if (!await AnyMissingAsync(context, application, ct))
        {
            return [];
        }

        var newest = Errors(context, application)
            .Where(x => x.Fingerprint == null)
            .OrderByDescending(x => x.Timestamp)
            .Take(MaxRecomputed);

        return await RecomputeAsync(newest, application, inAppDenylist, ct);
    }

    public static async Task<Dictionary<Guid, string>> RecomputeAsync(IQueryable<ClientEventLog> errors, string application, List<string> inAppDenylist, CancellationToken ct)
    {
        var rows = await errors
            .Select(x => new { x.Id, x.Name, x.Message, x.Stack, x.Url, x.Timestamp })
            .ToListAsync(ct);

        // Through the factory the flusher uses, so the same truncated text reaches the fingerprint.
        return rows.ToDictionary(
            x => x.Id,
            x => ErrorFingerprint.ComputeForOccurrence(
                ErrorOccurrenceFactory.FromError(ErrorSource.Client, x.Name, x.Message, x.Stack, x.Url ?? string.Empty, traceId: null, application, x.Timestamp),
                inAppDenylist));
    }

    // Asked of all errors, this would read every one of them once none lacks a fingerprint. An error without one was
    // received before those with one, and a stored time is at most a day before and five minutes after the receive time, so
    // when there is such an error, one lies within that spread of the oldest error.
    private static async Task<bool> AnyMissingAsync(DbContext context, string application, CancellationToken ct)
    {
        var oldest = await Errors(context, application)
            .OrderBy(x => x.Timestamp)
            .Select(x => (DateTime?)x.Timestamp)
            .FirstOrDefaultAsync(ct);
        if (oldest is null)
        {
            return false;
        }

        var until = oldest.Value + MaxClockSpread;

        return await Errors(context, application)
            .Where(x => x.Timestamp <= until)
            .AnyAsync(x => x.Fingerprint == null, ct);
    }

    private static IQueryable<ClientEventLog> Errors(DbContext context, string application)
        => context.Set<ClientEventLog>()
            .AsNoTracking()
            .Where(x => x.Application == application)
            .Where(x => x.Type == ClientEventType.Error);
}
