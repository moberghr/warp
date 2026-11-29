using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Warp.Core.Adapters;
using Warp.Core.Data.Entities;
using Warp.Core.Endpoints;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Webhooks;

namespace Warp.Core.Services;

// The outside world (§8.35): outbound calls, webhooks, and the counters that say how much of the call-log rows
// sampling and retention kept. Call rows are read for the covered window only, so every edge describes one span.
public sealed partial class TopologyQueryService<TContext>
{
    public const int DefaultMaxAdapterRows = 20_000;

    // The executor's Type is stored assembly-qualified; the assembly version in it changes between releases.
    private const string WebhookExecutorTypePrefix = "Warp.Core.Webhooks." + nameof(ExecuteWebhookDelivery) + ",";

    // An executor job's payload is Warp's own ExecuteWebhookDelivery { DeliveryId } (never host data). It is
    // parsed here only for the delivery id and never returned.
    private static Guid? ReadDeliveryId(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, nameof(ExecuteWebhookDelivery.DeliveryId), StringComparison.OrdinalIgnoreCase) && property.Value.TryGetGuid(out var id))
                {
                    return id;
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static HashSet<DateTime> Hours(DateTime spanStart, DateTime to)
    {
        var hours = new HashSet<DateTime>();
        for (var hour = spanStart; hour < to; hour = hour.AddHours(1))
        {
            hours.Add(hour);
        }

        return hours;
    }

    private async Task<Dictionary<Guid, TopologyWebhookRun>> LoadWebhookRuns(List<TopologyJobRow> jobs, CancellationToken ct)
    {
        var executorIds = jobs
            .Where(x => x.Type is not null)
            .Where(x => x.Type!.StartsWith(WebhookExecutorTypePrefix, StringComparison.Ordinal))
            .Select(x => x.Id);

        // The only read of Job.Message in the topology (§1.2): restricted to ExecuteWebhookDelivery executor jobs by the
        // type-name prefix above, whose payload is Warp's own { DeliveryId } and never host data. It is parsed for the
        // delivery id only, then dropped: never returned, never logged.
        var deliveryByJob = new Dictionary<Guid, Guid>();
        foreach (var chunk in Chunks(executorIds))
        {
            var rows = await _context.Set<Job>()
                .AsNoTracking()
                .Where(x => EF.Parameter(chunk).Contains(x.Id))
                .Select(x =>
                    new { x.Id, x.Message })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                if (ReadDeliveryId(row.Message) is { } deliveryId)
                {
                    deliveryByJob[row.Id] = deliveryId;
                }
            }
        }

        var deliveries = new Dictionary<Guid, (string EventType, WebhookDeliveryStatus Status)>();
        foreach (var chunk in Chunks(deliveryByJob.Values.Distinct()))
        {
            var rows = await _context.Set<WebhookDelivery>()
                .AsNoTracking()
                .Where(x => EF.Parameter(chunk).Contains(x.Id))
                .Select(x =>
                    new { x.Id, x.EventType, x.Status })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                deliveries[row.Id] = (row.EventType, row.Status);
            }
        }

        // A delivery swept by retention leaves its executor unexplained; it is dropped rather than drawn as a job.
        return deliveryByJob
            .Where(x => deliveries.ContainsKey(x.Value))
            .ToDictionary(x => x.Key, x => new TopologyWebhookRun(x.Value, deliveries[x.Value].EventType, deliveries[x.Value].Status));
    }

    private async Task<Dictionary<string, IReadOnlyDictionary<WebhookDeliveryStatus, long>>> LoadWebhookStatuses(DateTime from, DateTime to, CancellationToken ct)
    {
        var rows = await _context.Set<WebhookDelivery>()
            .AsNoTracking()
            .Where(x => x.CreatedAt >= from)
            .Where(x => x.CreatedAt < to)
            .GroupBy(x => new { x.EventType, x.Status })
            .Select(x =>
                new { x.Key.EventType, x.Key.Status, Count = x.LongCount() })
            .ToListAsync(ct);

        return rows
            .GroupBy(x => x.EventType, StringComparer.Ordinal)
            .ToDictionary(
                x => x.Key,
                x => (IReadOnlyDictionary<WebhookDeliveryStatus, long>)x.ToDictionary(y => y.Status, y => y.Count),
                StringComparer.Ordinal);
    }

    // Per adapter on its (AdapterName, Timestamp) index, newest first, then re-cut to the cap (as for jobs). The
    // warp-webhooks rows are the webhook attempts, already drawn as webhook nodes.
    private async Task<(List<TopologyAdapterCall> Calls, bool Truncated)> LoadAdapterCalls(DateTime from, DateTime to, CancellationToken ct)
    {
        var names = await _context.Set<AdapterDefinition>()
            .AsNoTracking()
            .Where(x => x.Name != WebhookConstants.AdapterName)
            .Select(x => x.Name)
            .ToListAsync(ct);

        var calls = new List<TopologyAdapterCall>();
        foreach (var name in names)
        {
            calls.AddRange(await _context.Set<AdapterCallLog>()
                .AsNoTracking()
                .Where(x => x.AdapterName == name)
                .Where(x => x.Timestamp >= from)
                .Where(x => x.Timestamp < to)
                .OrderByDescending(x => x.Timestamp)
                .Take(_maxAdapterRows + 1)
                .Select(x =>
                    new TopologyAdapterCall(x.Id, x.AdapterName, x.Operation, x.Application, x.Timestamp, x.Outcome, x.DurationMs, x.TraceId))
                .ToListAsync(ct));
        }

        if (calls.Count <= _maxAdapterRows)
        {
            return (calls, false);
        }

        return (calls.OrderByDescending(x => x.Timestamp).Take(_maxAdapterRows).ToList(), true);
    }

    // Counters count every call; rows are sampled (successes only) and trimmed by retention. Both are compared over
    // the same hour-snapped span [spanStart, to), the counters' resolution.
    private async Task<Dictionary<string, TopologySampling>> LoadAdapterSampling(DateTime spanStart, DateTime to, IEnumerable<string> adapters, CancellationToken ct)
    {
        var hours = Hours(spanStart, to);
        var sampling = new Dictionary<string, TopologySampling>(StringComparer.Ordinal);
        var wanted = adapters.ToList();
        if (wanted.Count == 0)
        {
            return sampling;
        }

        // One history read for every adapter (date-filtered), split in memory.
        var history = (await LoadHistory($"{AdapterCounterKeys.Prefix}:", spanStart, to, ct))
            .Select(x => AdapterCounterKeys.TryParseHistory(x.Key, out var name, out var outcome, out var hour)
                ? (Adapter: name, Outcome: outcome, Hour: hour, x.Value)
                : (Adapter: string.Empty, Outcome: string.Empty, Hour: default, x.Value))
            .Where(x => x.Adapter.Length > 0)
            .Where(x => hours.Contains(x.Hour))
            .Where(x => !string.Equals(x.Outcome, AdapterCounterKeys.DurationToken, StringComparison.Ordinal))
            .GroupBy(x => x.Adapter, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.Ordinal);
        foreach (var adapter in wanted)
        {
            var buckets = history.GetValueOrDefault(adapter) ?? [];
            var successToken = AdapterCounterKeys.OutcomeToken(AdapterCallOutcome.Success);
            var counterSuccesses = buckets
                .Where(x => string.Equals(x.Outcome, successToken, StringComparison.Ordinal))
                .Sum(x => x.Value);

            var rowSuccesses = await _context.Set<AdapterCallLog>()
                .AsNoTracking()
                .Where(x => x.AdapterName == adapter)
                .Where(x => x.Timestamp >= spanStart)
                .Where(x => x.Timestamp < to)
                .Where(x => x.Outcome == AdapterCallOutcome.Success)
                .LongCountAsync(ct);
            var oldestRow = await _context.Set<AdapterCallLog>()
                .AsNoTracking()
                .Where(x => x.AdapterName == adapter)
                .MinAsync(x => (DateTime?)x.Timestamp, ct);

            sampling[adapter] = Sampling(counterSuccesses, rowSuccesses, buckets.Select(x => (x.Hour, x.Value)), spanStart, oldestRow);
        }

        return sampling;
    }

    private async Task<Dictionary<string, TopologyEndpointCounters>> LoadEndpointCounters(DateTime spanStart, DateTime to, IEnumerable<TopologyEndpointCall> calls, CancellationToken ct)
    {
        var hours = Hours(spanStart, to);
        var failedToken = EndpointCounterKeys.OutcomeToken(AdapterCallOutcome.Failed);
        var successToken = EndpointCounterKeys.OutcomeToken(AdapterCallOutcome.Success);
        var history = (await LoadHistory($"{EndpointCounterKeys.Prefix}:", spanStart, to, ct))
            .Select(x => EndpointCounterKeys.TryParseHistory(x.Key, out var route, out var outcome, out var hour)
                ? (Route: route, Outcome: outcome, Hour: hour, x.Value)
                : (Route: string.Empty, Outcome: string.Empty, Hour: default, x.Value))
            .Where(x => x.Route.Length > 0)
            .Where(x => hours.Contains(x.Hour))
            .Where(x => !string.Equals(x.Outcome, EndpointCounterKeys.DurationToken, StringComparison.Ordinal))
            .GroupBy(x => x.Route, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.Ordinal);

        // Sampling and trimming are checked only for the routes the graph links (those with rows); a route seen
        // only in the counters is drawn from the counters alone.
        var linked = calls
            .Select(x => (x.Method, x.RouteTemplate))
            .Distinct();
        var flags = new Dictionary<string, TopologySampling>(StringComparer.Ordinal);
        foreach (var (method, template) in linked)
        {
            var route = TopologyGraphBuilder.EndpointName(method, template);
            var buckets = history.GetValueOrDefault(route) ?? [];
            var rowSuccesses = await _context.Set<EndpointCallLog>()
                .AsNoTracking()
                .Where(x => x.Method == method)
                .Where(x => x.RouteTemplate == template)
                .Where(x => x.Timestamp >= spanStart)
                .Where(x => x.Timestamp < to)
                .Where(x => x.Outcome == AdapterCallOutcome.Success)
                .LongCountAsync(ct);
            var oldestRow = await _context.Set<EndpointCallLog>()
                .AsNoTracking()
                .Where(x => x.Method == method)
                .Where(x => x.RouteTemplate == template)
                .MinAsync(x => (DateTime?)x.Timestamp, ct);
            var counterSuccesses = buckets
                .Where(x => string.Equals(x.Outcome, successToken, StringComparison.Ordinal))
                .Sum(x => x.Value);

            flags[route] = Sampling(counterSuccesses, rowSuccesses, buckets.Select(x => (x.Hour, x.Value)), spanStart, oldestRow);
        }

        return history.ToDictionary(
            x => x.Key,
            x =>
            {
                var flag = flags.GetValueOrDefault(x.Key);

                return new TopologyEndpointCounters(
                    x.Value.Sum(y => y.Value),
                    x.Value.Where(y => string.Equals(y.Outcome, failedToken, StringComparison.Ordinal)).Sum(y => y.Value),
                    Sampled: flag is not null && (flag.Scale > 1.01 || flag.SuccessesNotRecorded),
                    LowerBound: flag?.LowerBound == true);
            },
            StringComparer.Ordinal);
    }

    // Rows are trimmed inside the span when the oldest retained row is newer than the span start AND the counters
    // saw calls in an hour before that row's hour (otherwise there was simply no traffic earlier).
    private static TopologySampling Sampling(long counterSuccesses, long rowSuccesses, IEnumerable<(DateTime Hour, long Value)> buckets, DateTime spanStart, DateTime? oldestRow)
    {
        var trimmed = oldestRow is { } oldest
            && oldest > spanStart
            && buckets.Any(x => x.Hour < new DateTime(oldest.Year, oldest.Month, oldest.Day, oldest.Hour, 0, 0, DateTimeKind.Utc) && x.Value > 0);

        if (rowSuccesses == 0)
        {
            return new TopologySampling(1, SuccessesNotRecorded: counterSuccesses > 0, trimmed);
        }

        return new TopologySampling(Math.Max(1, (double)counterSuccesses / rowSuccesses), SuccessesNotRecorded: false, trimmed);
    }

    // Folded Statistic rows plus the Counter rows not yet folded, so the current hour is not missing (the same read
    // the adapter and endpoint pages make). Every history stamp (legacy hourly and tiered) starts with the date, so a
    // Contains per date the span touches keeps the read to those days instead of the whole hourly retention.
    private async Task<List<(string Key, long Value)>> LoadHistory(string prefix, DateTime from, DateTime to, CancellationToken ct)
    {
        var histMarker = $":{AdapterCounterKeys.HistoryMarker}:";
        var rows = new List<(string Key, long Value)>();
        for (var day = from.Date; day < to; day = day.AddDays(1))
        {
            var date = $":{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
            var aggregated = await _context.Set<Statistic>()
                .AsNoTracking()
                .Where(x => x.Key.StartsWith(prefix))
                .Where(x => x.Key.Contains(histMarker))
                .Where(x => x.Key.Contains(date))
                .Select(x =>
                    new { x.Key, x.Value })
                .ToListAsync(ct);
            var pending = await _context.Set<Counter>()
                .AsNoTracking()
                .Where(x => x.Key.StartsWith(prefix))
                .Where(x => x.Key.Contains(histMarker))
                .Where(x => x.Key.Contains(date))
                .GroupBy(x => x.Key)
                .Select(x =>
                    new { x.Key, Value = x.Sum(y => (long)y.Value) })
                .ToListAsync(ct);
            rows.AddRange(aggregated.Select(x => (x.Key, x.Value)));
            rows.AddRange(pending.Select(x => (x.Key, x.Value)));
        }

        return rows;
    }
}
