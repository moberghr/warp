using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Warp.Core.Adapters;
using Warp.Core.Data;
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

        // The filter matches as the database compares names, so a call is given its definition's spelling, not its row's.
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
                    new TopologyAdapterCall(x.Id, name, x.Operation, x.Application, x.Timestamp, x.Outcome, x.DurationMs, x.TraceId))
                .ToListAsync(ct));
        }

        if (calls.Count <= _maxAdapterRows)
        {
            return (calls, false);
        }

        return (calls.OrderByDescending(x => x.Timestamp).Take(_maxAdapterRows).ToList(), true);
    }

    // Counters count every call; rows are sampled (successes only), trimmed by retention and may be dropped by the lossy
    // recorder. Counters are hourly, so the keep ratio compares counters and rows over the same WHOLE hours: from the hour
    // of the window's start to the end of the hour holding its end (rows past `to` in that hour are counted too, so a
    // window ending mid-hour is not read as sampled). One grouped row count for every adapter, not one per adapter.
    private async Task<Dictionary<string, TopologySampling>> LoadAdapterSampling(DateTime spanStart, DateTime spanEnd, IEnumerable<string> adapters, StoreKeySpellings spellings, CancellationToken ct)
    {
        var wanted = adapters.Select(x => spellings.Of(StoreKeyDimension.Adapter, x)).ToList();
        if (wanted.Count == 0)
        {
            return new Dictionary<string, TopologySampling>(StringComparer.Ordinal);
        }

        var successToken = AdapterCounterKeys.OutcomeToken(AdapterCallOutcome.Success);
        var counters = (await LoadHistory($"{AdapterCounterKeys.Prefix}:", spanStart, spanEnd, ct))
            .Select(x => AdapterCounterKeys.TryParseHistory(x.Key, out var name, out var outcome, out var hour)
                ? (Adapter: name, Outcome: outcome, Hour: hour, x.Value)
                : (Adapter: string.Empty, Outcome: string.Empty, Hour: default, x.Value))
            .Where(x => x.Adapter.Length > 0)
            .Where(x => x.Hour >= spanStart)
            .Where(x => x.Hour < spanEnd)
            .Where(x => !string.Equals(x.Outcome, AdapterCounterKeys.DurationToken, StringComparison.Ordinal))
            .GroupBy(x => spellings.Of(StoreKeyDimension.Adapter, x.Adapter), StringComparer.Ordinal)
            .ToDictionary(
                x => x.Key,
                x => (Successes: x.Where(y => string.Equals(y.Outcome, successToken, StringComparison.Ordinal)).Sum(y => y.Value), Failures: x.Where(y => !string.Equals(y.Outcome, successToken, StringComparison.Ordinal)).Sum(y => y.Value)),
                StringComparer.Ordinal);

        var rows = await _context.Set<AdapterCallLog>()
            .AsNoTracking()
            .Where(x => EF.Parameter(wanted).Contains(x.AdapterName))
            .Where(x => x.Timestamp >= spanStart)
            .Where(x => x.Timestamp < spanEnd)
            .GroupBy(x => new { x.AdapterName, Success = x.Outcome == AdapterCallOutcome.Success })
            .Select(x =>
                new { x.Key.AdapterName, x.Key.Success, Count = x.LongCount() })
            .ToListAsync(ct);

        return wanted.ToDictionary(
            x => x,
            x =>
            {
                var counted = counters.GetValueOrDefault(x);
                var kept = rows.Where(y => string.Equals(spellings.Of(StoreKeyDimension.Adapter, y.AdapterName), x, StringComparison.Ordinal)).ToList();

                return Sampling(counted.Successes, counted.Failures, kept.Where(y => y.Success).Sum(y => y.Count), kept.Where(y => !y.Success).Sum(y => y.Count));
            },
            StringComparer.Ordinal);
    }

    // Every route with rows in the covered window, with its window counts (by application) and the keep ratio from the
    // same whole-hour comparison as for adapters. The route list comes from the hourly counters (date-filtered), so the
    // grouped row read seeks the (Method, RouteTemplate, Timestamp) index with IN lists instead of scanning the table.
    // An endpoint node's numbers are its WINDOW rows scaled by that ratio, never the hour-snapped counters, so a
    // previous window does not borrow the current window's traffic from a shared hour.
    private async Task<Dictionary<string, TopologyEndpointStats>> LoadEndpointStats(DateTime from, DateTime to, DateTime spanStart, DateTime spanEnd, StoreKeySpellings spellings, CancellationToken ct)
    {
        var successToken = EndpointCounterKeys.OutcomeToken(AdapterCallOutcome.Success);
        var counters = (await LoadHistory($"{EndpointCounterKeys.Prefix}:", spanStart, spanEnd, ct))
            .Select(x => EndpointCounterKeys.TryParseHistory(x.Key, out var route, out var outcome, out var hour)
                ? (Route: route, Outcome: outcome, Hour: hour, x.Value)
                : (Route: string.Empty, Outcome: string.Empty, Hour: default, x.Value))
            .Where(x => x.Route.Length > 0)
            .Where(x => x.Hour >= spanStart)
            .Where(x => x.Hour < spanEnd)
            .Where(x => !string.Equals(x.Outcome, EndpointCounterKeys.DurationToken, StringComparison.Ordinal))
            .GroupBy(x => spellings.Of(StoreKeyDimension.Route, x.Route), StringComparer.Ordinal)
            .ToDictionary(
                x => x.Key,
                x => (Successes: x.Where(y => string.Equals(y.Outcome, successToken, StringComparison.Ordinal)).Sum(y => y.Value), Failures: x.Where(y => !string.Equals(y.Outcome, successToken, StringComparison.Ordinal)).Sum(y => y.Value)),
                StringComparer.Ordinal);
        if (counters.Count == 0)
        {
            return new Dictionary<string, TopologyEndpointStats>(StringComparer.Ordinal);
        }

        var methods = counters.Keys.Select(x => x.Split(' ', 2)[0]).Distinct(StringComparer.Ordinal).ToList();
        var templates = counters.Keys.Select(x => x.Split(' ', 2)[^1]).Distinct(StringComparer.Ordinal).ToList();
        var rows = await _context.Set<EndpointCallLog>()
            .AsNoTracking()
            .Where(x => EF.Parameter(methods).Contains(x.Method))
            .Where(x => EF.Parameter(templates).Contains(x.RouteTemplate))
            .Where(x => x.Timestamp >= spanStart)
            .Where(x => x.Timestamp < spanEnd)
            .GroupBy(x => new { x.Method, x.RouteTemplate, x.Application, Success = x.Outcome == AdapterCallOutcome.Success, InWindow = x.Timestamp >= from && x.Timestamp < to })
            .Select(x =>
                new { x.Key.Method, x.Key.RouteTemplate, x.Key.Application, x.Key.Success, x.Key.InWindow, Count = x.LongCount() })
            .ToListAsync(ct);

        return rows
            .GroupBy(x => spellings.Of(StoreKeyDimension.Route, TopologyGraphBuilder.EndpointName(x.Method, x.RouteTemplate)), StringComparer.Ordinal)
            .Where(x => x.Any(y => y.InWindow))
            .ToDictionary(
                x => x.Key,
                x =>
                {
                    var counted = counters.GetValueOrDefault(x.Key);
                    var sampling = Sampling(counted.Successes, counted.Failures, x.Where(y => y.Success).Sum(y => y.Count), x.Where(y => !y.Success).Sum(y => y.Count));
                    var window = x.Where(y => y.InWindow).ToList();
                    var application = window
                        .Where(y => y.Application is not null)
                        .GroupBy(y => y.Application!, StringComparer.Ordinal)
                        .MaxBy(y => y.Sum(z => z.Count))
                        ?.Key;

                    return new TopologyEndpointStats(window.Where(y => y.Success).Sum(y => y.Count), window.Where(y => !y.Success).Sum(y => y.Count), application, sampling);
                },
                StringComparer.Ordinal);
    }

    // Failures are never sampled, so a counter/row gap in failures means rows were trimmed or dropped (lower bound), and
    // the success ratio is the keep ratio (sampling, and any trimming of successes, scaled back up).
    private static TopologySampling Sampling(long counterSuccesses, long counterFailures, long rowSuccesses, long rowFailures)
    {
        var lowerBound = counterFailures > rowFailures;
        if (rowSuccesses == 0)
        {
            return new TopologySampling(1, SuccessesNotRecorded: counterSuccesses > 0, lowerBound);
        }

        return new TopologySampling(Math.Max(1, (double)counterSuccesses / rowSuccesses), SuccessesNotRecorded: false, lowerBound);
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
