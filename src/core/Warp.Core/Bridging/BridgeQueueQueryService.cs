using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Warp.Core.BackgroundServices;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;

namespace Warp.Core.Bridging;

/// <summary>
/// The dashboard's Queues page (#441): every external queue a bridge receives from or sends to, with its numbers over a
/// window. Registered by <c>AddWarp</c>, so a dashboard-only process lists the queues its servers use; the nav shows the
/// page and the routes answer only when <see cref="HasQueuesAsync"/>.
/// </summary>
public interface IBridgeQueueQueryService
{
    /// <summary>Whether this process registers a listener or a send, or a server used one within <see cref="BridgeListenerStates.ForgetAfter"/>.</summary>
    Task<bool> HasQueuesAsync(CancellationToken ct);

    /// <summary>One row per queue, with its numbers over the last <paramref name="hours"/> (1 to 168).</summary>
    Task<IReadOnlyList<BridgeQueueModel>> ListAsync(int hours, CancellationToken ct);

    /// <summary>One queue with its series over the last <paramref name="hours"/>; null for an unknown id.</summary>
    Task<BridgeQueueDetailModel?> GetAsync(string id, int hours, CancellationToken ct);

    /// <summary>
    /// The messages the queue's listeners received, newest first, <paramref name="limit"/> (1 to 100) at a time; pass
    /// the previous page's <see cref="BridgeReceivedPageModel.Next"/> as <paramref name="before"/> for older ones. From
    /// the inbox, so only messages that became a job and only within <c>ReceivedMessageRetention</c>; no total count.
    /// </summary>
    Task<BridgeReceivedPageModel> RecentMessagesAsync(string id, string? before, int limit, CancellationToken ct);

    /// <summary>
    /// The messages bridges sent to the queue, newest first, like <see cref="RecentMessagesAsync"/>. Best effort: written
    /// in batches off the send job, so a crash can drop the last few seconds; successful sends only, within
    /// <c>SentMessageRetention</c>; no total count.
    /// </summary>
    Task<BridgeSentPageModel> SentMessagesAsync(string id, string? before, int limit, CancellationToken ct);
}

// Queues come from this process's registrations plus the identity rows running listeners and senders write (so a
// dashboard-only process sees them); one not used for ForgetAfter is left out. Numbers come from the BridgeQueueKeys
// counters: the window's time buckets, read from Statistic and the not-yet-folded Counter rows, every tier.
internal sealed class BridgeQueueQueryService : IBridgeQueueQueryService
{
    public const int MaxHours = 168;

    public const int MaxRecentMessages = 100;

    // Past this many days the key filter reads every bucket key of the family instead of one pattern per day.
    private const int MaxDayPatterns = 8;

    private readonly DbContext _context;
    private readonly IReadOnlyList<BridgeListenerRegistration> _listeners;
    private readonly IReadOnlyList<BridgeSendEndpoint> _sends;
    private readonly TimeProvider _time;
    private readonly int _fineMinutes;
    private readonly string _defaultQueue;

    public BridgeQueueQueryService(DbContext context, IEnumerable<BridgeListenerRegistration> listeners, IEnumerable<BridgeSendEndpoint> sends, TimeProvider time, WarpConfiguration configuration)
    {
        _fineMinutes = configuration.FineResolutionMinutes;
        _defaultQueue = configuration.DefaultQueue;
        _context = context;
        _listeners = [.. listeners];
        _sends = [.. sends];
        _time = time;
    }

    public async Task<bool> HasQueuesAsync(CancellationToken ct)
    {
        if (_listeners.Count > 0 || _sends.Count > 0)
        {
            return true;
        }

        var since = Unix(_time.GetUtcNow().UtcDateTime - BridgeListenerStates.ForgetAfter);

        return await _context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(BridgeListenerStats.IdentityPrefix) || x.Key.StartsWith(BridgeListenerStats.SendIdentityPrefix))
            .Where(x => x.Value >= since)
            .AnyAsync(ct);
    }

    public async Task<IReadOnlyList<BridgeQueueModel>> ListAsync(int hours, CancellationToken ct)
    {
        var (from, to) = Window(hours);
        var queues = await QueuesAsync(ct);
        var buckets = await BucketsAsync(from, to, ct);

        foreach (var queue in queues)
        {
            queue.Stats = Stats(buckets.Where(x => string.Equals(x.QueueId, queue.Id, StringComparison.Ordinal)));
        }

        return queues;
    }

    public async Task<BridgeQueueDetailModel?> GetAsync(string id, int hours, CancellationToken ct)
    {
        var (from, to) = Window(hours);
        var queue = (await QueuesAsync(ct)).Find(x => string.Equals(x.Id, id, StringComparison.Ordinal));
        if (queue is null)
        {
            return null;
        }

        var buckets = (await BucketsAsync(from, to, ct, id))
            .Where(x => string.Equals(x.QueueId, id, StringComparison.Ordinal))
            .ToList();
        queue.Stats = Stats(buckets);

        var points = buckets
            .Where(x => x.Token is not null)
            .GroupBy(x => (x.Start, x.Minutes))
            .OrderBy(x => x.Key.Start)
            .Select(x => new BridgeQueuePointModel
            {
                Start = x.Key.Start,
                Minutes = x.Key.Minutes,
                Received = Sum(x, BridgeQueueKeys.Received),
                Duplicates = Sum(x, BridgeQueueKeys.Duplicate),
                Unmapped = Sum(x, BridgeQueueKeys.Unmapped),
                ReceiveFailures = Sum(x, BridgeQueueKeys.ReceiveFailed),
                Sent = Sum(x, BridgeQueueKeys.Sent),
                SendFailures = Sum(x, BridgeQueueKeys.SendFailed),
            })
            .ToList();

        var warpQueues = new List<BridgeWarpQueueWaitModel>();
        foreach (var warpQueue in queue.Listeners.Select(x => x.Queue ?? _defaultQueue).Distinct(StoreKeyComparer.ForNames(_context)))
        {
            warpQueues.Add(await WarpQueueWaitAsync(warpQueue, from, to, ct));
        }

        return new BridgeQueueDetailModel
        {
            Queue = queue,
            From = from,
            To = to,
            Points = points,
            WarpQueues = warpQueues,
        };
    }

    public async Task<BridgeReceivedPageModel> RecentMessagesAsync(string id, string? before, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, MaxRecentMessages);
        var rows = _context.Set<ReceivedMessage>()
            .AsNoTracking()
            .Where(x => x.QueueId == id);

        // Keyset on (ReceivedAt, Id), both descending: a seek on the (QueueId, ReceivedAt, Id) index, stable when a batch
        // shares one ReceivedAt.
        if (ParseCursor(before) is { } cursor)
        {
            rows = rows.Where(x => x.ReceivedAt < cursor.ReceivedAt || (x.ReceivedAt == cursor.ReceivedAt && x.Id.CompareTo(cursor.Id) < 0));
        }

        var page = await rows
            .OrderByDescending(x => x.ReceivedAt)
            .ThenByDescending(x => x.Id)
            .Take(take + 1)
            .Select(x =>
                new
                {
                    x.Id,
                    x.ReceivedAt,
                    x.TypeName,
                    x.JobId,
                    x.MessageId,
                    x.SentAt,
                })
            .ToListAsync(ct);

        // Two-step (§5.2): the jobs' current state by primary key, for this page only.
        var jobIds = page
            .Take(take)
            .Where(x => x.JobId is not null)
            .Select(x => x.JobId!.Value)
            .ToList();
        var states = await JobsAsync(jobIds, ct);

        var items = page
            .Take(take)
            .Select(x =>
                new BridgeReceivedMessageModel
                {
                    ReceivedAt = x.ReceivedAt,
                    TypeName = x.TypeName,
                    JobId = x.JobId,
                    JobState = x.JobId is { } jobId && states.TryGetValue(jobId, out var job) ? job.CurrentState : null,
                    JobType = x.JobId is { } typedId && states.TryGetValue(typedId, out var typed) ? typed.Type : null,
                    WaitMs = x.SentAt is { } sent ? Math.Max(0, (x.ReceivedAt - sent).TotalMilliseconds) : null,
                    MessageId = x.MessageId,
                })
            .ToList();

        return new BridgeReceivedPageModel
        {
            Items = items,
            Next = page.Count > take ? Cursor(page[take - 1].ReceivedAt, page[take - 1].Id) : null,
        };
    }

    public async Task<BridgeSentPageModel> SentMessagesAsync(string id, string? before, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, MaxRecentMessages);
        var rows = _context.Set<SentMessage>()
            .AsNoTracking()
            .Where(x => x.QueueId == id);

        // Keyset on (SentAt, Id), both descending: a seek on the (QueueId, SentAt, Id) index.
        if (ParseCursor(before) is { } cursor)
        {
            rows = rows.Where(x => x.SentAt < cursor.ReceivedAt || (x.SentAt == cursor.ReceivedAt && x.Id.CompareTo(cursor.Id) < 0));
        }

        var page = await rows
            .OrderByDescending(x => x.SentAt)
            .ThenByDescending(x => x.Id)
            .Take(take + 1)
            .Select(x =>
                new
                {
                    x.Id,
                    x.SentAt,
                    x.TypeName,
                    x.JobId,
                    x.MessageId,
                    x.DurationMs,
                })
            .ToListAsync(ct);

        // Two-step (§5.2): the send jobs' current state by primary key, for this page only.
        var jobs = await JobsAsync([.. page.Take(take).Select(x => x.JobId)], ct);
        var items = page
            .Take(take)
            .Select(x =>
                new BridgeSentMessageModel
                {
                    SentAt = x.SentAt,
                    TypeName = x.TypeName,
                    JobId = x.JobId,
                    JobState = jobs.TryGetValue(x.JobId, out var job) ? job.CurrentState : null,
                    JobType = jobs.TryGetValue(x.JobId, out var typed) ? typed.Type : null,
                    SendMs = x.DurationMs,
                    MessageId = x.MessageId,
                })
            .ToList();

        return new BridgeSentPageModel
        {
            Items = items,
            Next = page.Count > take ? Cursor(page[take - 1].SentAt, page[take - 1].Id) : null,
        };
    }

    internal static string Cursor(DateTime receivedAt, Guid id) =>
        string.Create(CultureInfo.InvariantCulture, $"{receivedAt.Ticks}.{id:N}");

    internal static (DateTime ReceivedAt, Guid Id)? ParseCursor(string? cursor)
    {
        var dot = cursor?.IndexOf('.', StringComparison.Ordinal) ?? -1;
        if (dot <= 0
            || !long.TryParse(cursor![..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTime.MaxValue.Ticks
            || !Guid.TryParseExact(cursor[(dot + 1)..], "N", out var id))
        {
            return null;
        }

        return (new DateTime(ticks, DateTimeKind.Utc), id);
    }

    internal static string StateOf(IReadOnlyCollection<BackgroundServiceStatus> statuses, DateTime? lastReceive, DateTime? lastError, DateTime now)
    {
        if (statuses.Count == 0)
        {
            return BridgeListenerStates.Stopped;
        }

        if (statuses.Any(x => x is BackgroundServiceStatus.Faulted or BackgroundServiceStatus.Restarting or BackgroundServiceStatus.ConfigurationMismatch))
        {
            return BridgeListenerStates.Failing;
        }

        var failedSinceLastReceive = lastError is { } error
            && (lastReceive is null || error > lastReceive)
            && now - error < BridgeListenerStates.FailingWindow;

        return failedSinceLastReceive ? BridgeListenerStates.Failing : BridgeListenerStates.Running;
    }

    internal static BridgeQueueStatsModel Stats(IEnumerable<Bucket> buckets)
    {
        var list = buckets as IReadOnlyCollection<Bucket> ?? [.. buckets];

        return new BridgeQueueStatsModel
        {
            Received = Sum(list, BridgeQueueKeys.Received),
            Duplicates = Sum(list, BridgeQueueKeys.Duplicate),
            Unmapped = Sum(list, BridgeQueueKeys.Unmapped),
            ReceiveFailures = Sum(list, BridgeQueueKeys.ReceiveFailed),
            Sent = Sum(list, BridgeQueueKeys.Sent),
            SendFailures = Sum(list, BridgeQueueKeys.SendFailed),
            WaitP50Ms = BridgeQueueKeys.Percentile(HistogramOf(list, BridgeQueueKeys.WaitHistogram), 50),
            WaitP95Ms = BridgeQueueKeys.Percentile(HistogramOf(list, BridgeQueueKeys.WaitHistogram), 95),
            SendP50Ms = BridgeQueueKeys.Percentile(HistogramOf(list, BridgeQueueKeys.SendHistogram), 50),
            SendP95Ms = BridgeQueueKeys.Percentile(HistogramOf(list, BridgeQueueKeys.SendHistogram), 95),
        };
    }

    private static long Sum(IEnumerable<Bucket> buckets, string token) =>
        buckets.Where(x => string.Equals(x.Token, token, StringComparison.Ordinal)).Sum(x => x.Value);

    private static Dictionary<int, long> HistogramOf(IEnumerable<Bucket> buckets, string histogram) =>
        buckets
            .Where(x => string.Equals(x.Histogram, histogram, StringComparison.Ordinal))
            .GroupBy(x => x.UpperMs)
            .ToDictionary(x => x.Key, x => x.Sum(y => y.Value));

    private static BridgeQueueDepthModel? DepthOf(Dictionary<string, long> gauges, string queueId)
    {
        if (!gauges.TryGetValue(BridgeListenerStats.DepthAt(queueId), out var at) || !gauges.TryGetValue(BridgeListenerStats.Depth(queueId), out var messages))
        {
            return null;
        }

        return new BridgeQueueDepthModel
        {
            Messages = messages,
            InFlight = gauges.TryGetValue(BridgeListenerStats.InFlight(queueId), out var inFlight) ? inFlight : null,
            OldestMessageAgeMs = gauges.TryGetValue(BridgeListenerStats.OldestAge(queueId), out var age) ? age : null,
            MeasuredAt = BridgeListenerStats.ToTime(at)!.Value,
        };
    }

    private static long Unix(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static int MinutesOf(MetricTier tier, int fineMinutes) => tier switch
    {
        MetricTier.Fine => fineMinutes,
        MetricTier.Hourly => 60,
        _ => 1440,
    };

    private (DateTime From, DateTime To) Window(int hours)
    {
        var to = _time.GetUtcNow().UtcDateTime;

        return (to.AddHours(-Math.Clamp(hours, 1, MaxHours)), to);
    }

    // Every queue known here or registered by a server lately, with its listeners' state.
    private async Task<List<BridgeQueueModel>> QueuesAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var since = Unix(now - BridgeListenerStates.ForgetAfter);
        var identities = await _context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(BridgeListenerStats.IdentityPrefix) || x.Key.StartsWith(BridgeListenerStats.SendIdentityPrefix) || x.Key.StartsWith(BridgeListenerStats.GaugePrefix))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(ct);

        // Gauge keys are matched as the database compares them: a row keeps the spelling it was first written with.
        var keyComparer = StoreKeyComparer.For(_context);
        var nameComparer = StoreKeyComparer.ForNames(_context);
        var gauges = new Dictionary<string, long>(keyComparer);
        foreach (var row in identities)
        {
            gauges.TryAdd(row.Key, row.Value);
        }

        // For the same reason two spellings of a name are one listener, but only on one queue: broker names can be case
        // sensitive, and "sqs:Orders" and "sqs:orders" on two addresses are two listeners to show.
        var listeners = new Dictionary<string, (BridgeListenerRegistration Listener, DateTime? SeenAt)>(StringComparer.Ordinal);
        string KeyOf(BridgeListenerRegistration listener) => listeners
            .Where(x => nameComparer.Equals(x.Key, listener.Name))
            .Where(x => string.Equals(x.Value.Listener.Kind, listener.Kind, StringComparison.Ordinal))
            .Where(x => string.Equals(x.Value.Listener.Address, listener.Address, StringComparison.Ordinal))
            .Select(x => x.Key)
            .FirstOrDefault() ?? listener.Name;

        foreach (var row in identities.Where(x => x.Value >= since))
        {
            if (BridgeListenerStats.ParseIdentity(row.Key) is { } listener)
            {
                listeners[KeyOf(listener)] = (listener, BridgeListenerStats.ToTime(row.Value));
            }
        }

        foreach (var listener in _listeners)
        {
            var key = KeyOf(listener);
            listeners[key] = (listener, listeners.TryGetValue(key, out var known) ? known.SeenAt : null);
        }

        var sentTo = _sends
            .Select(x => (x.Kind, x.Address))
            .Concat(identities
                .Where(x => x.Value >= since)
                .Select(x => BridgeListenerStats.ParseSendIdentity(x.Key))
                .Where(x => x is not null)
                .Select(x => x!.Value))
            .ToHashSet();

        var names = listeners.Keys.ToList();
        var instances = await _context.Set<BackgroundServiceInstance>()
            .AsNoTracking()
            .Where(x => names.Contains(x.ServiceName))
            .Select(x => new { x.ServiceName, x.Status })
            .ToListAsync(ct);

        var listenerModels = listeners.Values
            .Select(x =>
            {
                var statuses = instances
                    .Where(y => nameComparer.Equals(y.ServiceName, x.Listener.Name))
                    .Select(y => y.Status)
                    .ToList();
                var lastReceive = BridgeListenerStats.ToTime(gauges.TryGetValue(BridgeListenerStats.LastReceive(x.Listener.Name), out var r) ? r : null);
                var lastError = BridgeListenerStats.ToTime(gauges.TryGetValue(BridgeListenerStats.LastError(x.Listener.Name), out var e) ? e : null);

                return new BridgeListenerModel
                {
                    Name = x.Listener.Name,
                    Kind = x.Listener.Kind,
                    Address = x.Listener.Address,
                    Queue = x.Listener.Queue,
                    State = StateOf(statuses, lastReceive, lastError, now),
                    Instances = statuses.Count(y => y == BackgroundServiceStatus.Running),
                    LastSeenAt = x.SeenAt,
                    LastReceiveAt = lastReceive,
                    LastErrorAt = lastError,
                };
            })
            .ToList();

        return
        [
            .. listenerModels
                .Select(x => (x.Kind, x.Address))
                .Concat(sentTo)
                .Distinct()
                .Select(x => new BridgeQueueModel
                {
                    Id = BridgeQueueKeys.QueueId(x.Kind, x.Address),
                    Depth = DepthOf(gauges, BridgeQueueKeys.QueueId(x.Kind, x.Address)),
                    Kind = x.Kind,
                    Address = x.Address,
                    Listeners = [.. listenerModels.Where(y => string.Equals(y.Kind, x.Kind, StringComparison.Ordinal) && string.Equals(y.Address, x.Address, StringComparison.Ordinal)).OrderBy(y => y.Name, StringComparer.Ordinal)],
                    SentTo = sentTo.Contains(x),
                })
                .OrderBy(x => x.Address, StringComparer.Ordinal),
        ];
    }

    // The window's bridgeq bucket rows, folded and pending alike, parsed. A bucket counts when it starts inside the window.
    // Every queue's buckets, or one queue's (the detail page): its keys start with bridgeq:{id}, the id a fixed-length
    // hash, followed by ':' (a count) or '.' (a histogram).
    private async Task<List<Bucket>> BucketsAsync(DateTime from, DateTime to, CancellationToken ct, string? onlyQueueId = null)
    {
        var patterns = BucketKeyFilters.ForWindow(from, to, MaxDayPatterns);
        var prefix = onlyQueueId is null ? BridgeQueueKeys.Prefix + ":" : $"{BridgeQueueKeys.Prefix}:{onlyQueueId}";

        var folded = await BucketKeyFilters.WhereKeyLikeAny(_context.Set<Statistic>().AsNoTracking(), x => x.Key, patterns)
            .Where(x => x.Key.StartsWith(prefix))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(ct);
        var pending = await BucketKeyFilters.WhereKeyLikeAny(_context.Set<Counter>().AsNoTracking(), x => x.Key, patterns)
            .Where(x => x.Key.StartsWith(prefix))
            .GroupBy(x => x.Key)
            .Select(x => new { x.Key, Value = x.Sum(y => (long)y.Value) })
            .ToListAsync(ct);

        var buckets = new List<Bucket>();
        foreach (var row in folded.Concat(pending))
        {
            if (!MetricTiers.TryClassifyKey(row.Key, out var baseKey, out var tier, out var start)
                || start < MetricTiers.BucketStart(tier, from, _fineMinutes)
                || !BridgeQueueKeys.TryParse(baseKey, out var queueId, out var token, out var histogram, out var upperMs))
            {
                continue;
            }

            buckets.Add(new Bucket(queueId, start, MinutesOf(tier, _fineMinutes), token, histogram, upperMs, row.Value));
        }

        return buckets;
    }

    // The §8.26 queue-wait of one Warp queue over the window: its tiered count and latency histogram.
    private async Task<BridgeWarpQueueWaitModel> WarpQueueWaitAsync(string queue, DateTime from, DateTime to, CancellationToken ct)
    {
        var prefix = $"{QueueWaitKeys.Prefix}:{QueueWaitKeys.Sanitize(queue)}:";
        var keyComparer = StoreKeyComparer.For(_context);
        var patterns = BucketKeyFilters.ForWindow(from, to, MaxDayPatterns);
        var folded = await BucketKeyFilters.WhereKeyLikeAny(_context.Set<Statistic>().AsNoTracking(), x => x.Key, patterns)
            .Where(x => x.Key.StartsWith(prefix))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(ct);
        var pending = await BucketKeyFilters.WhereKeyLikeAny(_context.Set<Counter>().AsNoTracking(), x => x.Key, patterns)
            .Where(x => x.Key.StartsWith(prefix))
            .GroupBy(x => x.Key)
            .Select(x => new { x.Key, Value = x.Sum(y => (long)y.Value) })
            .ToListAsync(ct);

        var histogram = new Dictionary<int, long>();
        long claimed = 0;
        var countKey = $"{prefix}{QueueWaitKeys.HistoryMarker}:{QueueWaitKeys.CountToken}";
        var pctPrefix = $"{prefix}{QueueWaitKeys.PctHistoryMarker}:";
        foreach (var row in folded.Concat(pending))
        {
            if (!MetricTiers.TryClassifyKey(row.Key, out var baseKey, out var tier, out var start) || start < MetricTiers.BucketStart(tier, from, _fineMinutes))
            {
                continue;
            }

            // Matched as the database compared them in the reads above: a row may hold another spelling of the queue.
            var lastColon = baseKey.LastIndexOf(':');
            if (keyComparer.Equals(baseKey, countKey))
            {
                claimed += row.Value;
            }
            else if (keyComparer.Equals(baseKey[..(lastColon + 1)], pctPrefix) && int.TryParse(baseKey[(lastColon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bound))
            {
                histogram[bound] = histogram.GetValueOrDefault(bound) + row.Value;
            }
        }

        return new BridgeWarpQueueWaitModel
        {
            Queue = queue,
            Claimed = claimed,
            WaitP50Ms = histogram.Count == 0 ? null : SloMath.Percentile(histogram, 50),
            WaitP95Ms = histogram.Count == 0 ? null : SloMath.Percentile(histogram, 95),
        };
    }

    internal sealed record Bucket(string QueueId, DateTime Start, int Minutes, string? Token, string? Histogram, int UpperMs, long Value);

    private async Task<Dictionary<Guid, (State CurrentState, string? Type)>> JobsAsync(List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var jobs = await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.CurrentState, x.Type })
            .ToListAsync(ct);

        return jobs.ToDictionary(x => x.Id, x => (x.CurrentState, x.Type));
    }
}
