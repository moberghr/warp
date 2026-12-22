using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Logging;
using Warp.Core.Notifiers;
using Warp.Core.Services;

namespace Warp.Worker.Services;

/// <summary>
/// Drains the write-optimized <see cref="ErrorOccurrence"/> inbox and folds it into durable <see cref="ErrorGroup"/>
/// issues off the worker hot path (§8.29) — the error-signal analogue of <see cref="CounterAggregator{TContext}"/>.
/// Computes the fingerprint here (never on the worker), upserts the group (count / first-last-seen / sample),
/// writes the hourly trend Counter, guards cardinality with a per-source <c>{other}</c> bucket, and detects
/// regressions. Drain-and-delete is exactly-once by construction (no cursor). A regression fires
/// <see cref="IssueRegressedEvent"/> from <see cref="OnCommittedAsync"/> so it's dispatched post-commit (§8.25).
/// </summary>
internal sealed class ErrorGroupAggregator<TContext> : IServerTask, IReportsBacklog
    where TContext : DbContext
{
    private const int DrainBatchSize = 1000;

    // See the loop in ExecuteAsync and CounterAggregator.MaxBatchesPerTick for why this cap exists.
    private const int MaxBatchesPerTick = 20;

    private const string OtherToken = "{other}";

    private const int MaxSamples = 10;

    private const int MaxReleasesPerIssue = 50;

    private const int SampleMessageMax = 300;

    private const int MaxSamplesJsonLength = 4000;

    private readonly DbContext _context;
    private readonly WarpServerConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly WarpNotifierDispatcher _notifierDispatcher;
    private readonly ClientIssueAdmissions _clientIssueAdmissions;
    private readonly ILogger<ErrorGroupAggregator<TContext>> _logger;
    private readonly List<IssueRegressedEvent> _pendingRegressions = [];
    private readonly HashSet<(ErrorSource Source, FoldReason Reason)> _cardinalityCappedWarned = [];
    private bool _backlogRemains;

    public ErrorGroupAggregator(
        IWarpServerContext serverContext,
        IOptions<WarpServerConfiguration> configuration,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider timeProvider,
        WarpNotifierDispatcher notifierDispatcher,
        ClientIssueAdmissions clientIssueAdmissions,
        ILogger<ErrorGroupAggregator<TContext>> logger)
    {
        _context = serverContext.Context;
        _configuration = configuration.Value;
        _timeProvider = timeProvider;
        _notifierDispatcher = notifierDispatcher;
        _clientIssueAdmissions = clientIssueAdmissions;
        _logger = logger;
    }

    public string Name => "AggregateErrorGroups";

    public string? LockKey => "warp:error-grouping";

    public TimeSpan? DefaultInterval => _configuration.ErrorGroupingInterval;

    // With MaxBatchesPerTick bounding one tick, a backlog has to drain across consecutive ticks
    // rather than waiting a whole ErrorGroupingInterval between slices. Only a tick that stopped at the cap reruns
    // (BacklogRemains): one that emptied the inbox waits for its next due time even though it did work.
    public bool RerunImmediately => true;

    public bool BacklogRemains => _backlogRemains;

    // Re-ticking means this runs far more often than its interval, and every logged run costs a
    // ServerTask UPDATE plus a ServerLog INSERT. ExpirationCleanup sizes ServerLog retention as
    // "300 runs" from the interval, so logging each drain would both amplify writes and blow that
    // estimate. Same stance as the other high-frequency metrics tasks (Heartbeat, BacklogSampler,
    // SloEvaluator, StatisticRollup) — a failure still logs.
    public bool LogOnSuccess => false;

    public async Task<string?> ExecuteAsync(CancellationToken ct)
    {
        _pendingRegressions.Clear();
        _cardinalityCappedWarned.Clear();

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // Probe the inbox BEFORE loading the cardinality guard. On an idle server the inbox is empty on
        // every tick, and the guard query below exists only to cap groups we are about to create — so
        // loading it first meant paying a GroupBy over ErrorGroup on every tick to guard against overflow
        // that cannot happen. Probing first makes an idle tick a single cheap SELECT. Measured as ~10 of
        // 87 commands per 30s on an idle dispatcher-push server, second only to the two oldest loops.
        var hasWork = await _context.Set<ErrorOccurrence>().AnyAsync(ct);
        if (!hasWork)
        {
            return null;
        }

        // Per-source distinct-group counts for the cardinality guard — loaded once; incremented as we create.
        var sourceCounts = await _context.Set<ErrorGroup>()
            .GroupBy(x => x.Source)
            .Select(x => new { Source = x.Key, Count = x.Count() })
            .ToDictionaryAsync(x => x.Source, x => x.Count, ct);

        var total = 0;

        // Bounded for the same reason as CounterAggregator.MaxBatchesPerTick — see the comment there.
        // LocksWithTransaction is true, so nothing below commits until ExecuteAsync returns, and an
        // unbounded drain holds ONE transaction open until the inbox is empty. That pins the database's
        // vacuum horizon, which stops autovacuum reclaiming the job table's dead tuples and degrades the
        // worker's claim scan. The exposure here is worse than the counter case, not better: this inbox
        // only fills during a burst of failures, so the unbounded drain would fire precisely when the
        // system is already struggling.
        for (var drained = 0; drained < MaxBatchesPerTick; drained++)
        {
            var batch = await _context.Set<ErrorOccurrence>()
                .AsNoTracking()
                .OrderBy(x => x.Timestamp)
                .Take(DrainBatchSize)
                .ToListAsync(ct);

            if (batch.Count == 0)
            {
                _backlogRemains = false;

                break;
            }

            await FoldBatchAsync(batch, sourceCounts, now, ct);
            await _context.SaveChangesAsync(ct);

            // One statement for the batch, the ids as one parameter. Removed through the change tracker, every
            // occurrence was a DELETE of its own, so a pass over a burst of failures sent one statement per failure.
            var ids = batch.ConvertAll(x => x.Id);
            await _context.Set<ErrorOccurrence>()
                .Where(x => EF.Parameter(ids).Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            total += batch.Count;

            // A short batch read the whole inbox: rows written since then are the next tick's. Reading again folded
            // the few rows a steady stream of failures had added meanwhile, batch after batch up to the cap.
            _backlogRemains = batch.Count == DrainBatchSize;
            if (!_backlogRemains)
            {
                break;
            }
        }

        return total > 0 ? $"Grouped {total} error occurrence(s)" : null;
    }

    public async Task OnCommittedAsync(CancellationToken ct)
    {
        foreach (var evt in _pendingRegressions)
        {
            await _notifierDispatcher.DispatchAsync(evt, CancellationToken.None);
        }
    }

    private async Task FoldBatchAsync(List<ErrorOccurrence> batch, Dictionary<ErrorSource, int> sourceCounts, DateTime now, CancellationToken ct)
    {
        var resolved = batch.ConvertAll(Resolve);

        // Load every group this batch might touch — the real fingerprints AND the per-source {other} buckets.
        var fingerprints = resolved.Select(x => x.Fingerprint).ToHashSet(StringComparer.Ordinal);
        foreach (var source in resolved.Select(x => x.Occurrence.Source).Distinct())
        {
            fingerprints.Add(OtherFingerprint(source));
        }

        var wanted = fingerprints.ToList();
        var groups = (await _context.Set<ErrorGroup>()
                .Where(x => wanted.Contains(x.Fingerprint))
                .ToListAsync(ct))
            .ToDictionary(x => x.Fingerprint, StringComparer.Ordinal);

        var seen = new List<SeenRelease>();
        var folded = 0;
        foreach (var perFingerprint in resolved.GroupBy(x => x.Fingerprint, StringComparer.Ordinal))
        {
            var items = perFingerprint.ToList();

            var effective = ResolveCardinality(items[0], groups, sourceCounts, now);
            var isOther = IsOther(effective);
            if (isOther && !IsOther(items[0]))
            {
                folded += items.Count;
            }

            UpsertGroup(effective, isOther, items, groups, sourceCounts, now);

            // The {other} bucket holds unrelated errors, so a release says nothing about it.
            if (!isOther)
            {
                seen.AddRange(items
                    .Select(x => x.Occurrence)
                    .Where(x => !string.IsNullOrEmpty(x.Version))
                    .GroupBy(x => (Application: x.Application ?? string.Empty, Version: x.Version!))
                    .Select(x => new SeenRelease(groups[effective.Fingerprint].Id, x.Key.Application, x.Key.Version, x.Min(y => y.Timestamp))));
            }

            // Hourly trend Counters (survive raw-row and even ErrorGroup cleanup, §8.22), one row per hour and per
            // (application, hour) the occurrences fall in: counter rows fold, so a batch spanning two hours or two
            // applications writes each its own count.
            _context.Set<Counter>().AddRange(items
                .GroupBy(x => ErrorGroupKeys.HourlyKey(effective.Fingerprint, x.Occurrence.Timestamp), StringComparer.Ordinal)
                .Select(x =>
                    new Counter { Key = x.Key, Value = x.Count() }));
            _context.Set<Counter>().AddRange(items
                .Where(x => x.Occurrence.Application is not null)
                .GroupBy(x => ErrorGroupKeys.HourlyAppKey(effective.Fingerprint, x.Occurrence.Application!, x.Occurrence.Timestamp), StringComparer.Ordinal)
                .Select(x =>
                    new Counter { Key = x.Key, Value = x.Count() }));
        }

        if (folded > 0)
        {
            // Folded, not lost ({other} counts them), but shown with the dropped records (§8.32) so an operator sees a
            // cap at work: one row per batch. Written in this save, so a rolled-back pass counts nothing.
            var tier = MetricTiers.Suffix(MetricTier.Fine, now, _configuration.FineResolutionMinutes);
            _context.Set<Counter>().Add(new Counter { Key = DroppedRecordKeys.History(DropPipeline.Issues, tier), Value = folded });
        }

        await AddNewReleasesAsync(seen, ct);
    }

    // One read while nothing is new: the rows of these issues and releases, tracked so a late occurrence can move a
    // release's first sighting earlier (the overview matches it to the group's FirstSeenAt, which moves the same way).
    private async Task AddNewReleasesAsync(List<SeenRelease> seen, CancellationToken ct)
    {
        if (seen.Count == 0)
        {
            return;
        }

        var groupIds = seen
            .Select(x => x.GroupId)
            .Distinct()
            .ToList();
        var names = seen
            .Select(x => x.Release)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var known = (await _context.Set<ErrorGroupRelease>()
                .Where(x => EF.Parameter(groupIds).Contains(x.ErrorGroupId))
                .Where(x => EF.Parameter(names).Contains(x.Release))
                .ToListAsync(ct))
            .ToLookup(x => (x.ErrorGroupId, x.Application, x.Release));

        var added = new List<SeenRelease>();
        foreach (var release in seen)
        {
            var rows = known[(release.GroupId, release.Application, release.Release)].ToList();
            if (rows.Count == 0)
            {
                added.Add(release);
            }

            foreach (var row in rows.Where(x => release.FirstSeenAt < x.FirstSeenAt))
            {
                row.FirstSeenAt = release.FirstSeenAt;
            }
        }

        if (added.Count == 0)
        {
            return;
        }

        // At most MaxReleasesPerIssue rows per issue, so this read is bounded; the same tracked instances as above.
        var addedTo = added
            .Select(x => x.GroupId)
            .Distinct()
            .ToList();
        var stored = (await _context.Set<ErrorGroupRelease>()
                .Where(x => EF.Parameter(addedTo).Contains(x.ErrorGroupId))
                .ToListAsync(ct))
            .ToLookup(x => x.ErrorGroupId);

        foreach (var perGroup in added.GroupBy(x => x.GroupId))
        {
            var existing = stored[perGroup.Key].ToList();
            var fresh = perGroup
                .Select(x =>
                    new ErrorGroupRelease
                    {
                        ErrorGroupId = x.GroupId,
                        Application = x.Application,
                        Release = x.Release,
                        FirstSeenAt = x.FirstSeenAt,
                    })
                .ToList();

            // The earliest ones are kept: the first release is what the rows are for, so an earlier release arriving
            // late displaces the latest kept one.
            var kept = existing
                .Concat(fresh)
                .OrderBy(x => x.FirstSeenAt)
                .Take(MaxReleasesPerIssue)
                .ToHashSet();
            _context.Set<ErrorGroupRelease>().AddRange(fresh.Where(kept.Contains));
            _context.Set<ErrorGroupRelease>().RemoveRange(existing.Where(x => !kept.Contains(x)));
        }
    }

    // When the source is already at the distinct-group cap, a genuinely-new fingerprint collapses into the
    // per-source {other} bucket so the row count stays bounded (§8.19/§8.27). Under the cap, the client source also
    // opens at most MaxNewClientIssuesPerMinute new issues a minute, for all applications together (the page chooses
    // its application name), so a burst of new names is spread over minutes. A folded occurrence takes no place.
    private ResolvedOccurrence ResolveCardinality(ResolvedOccurrence item, Dictionary<string, ErrorGroup> groups, Dictionary<ErrorSource, int> sourceCounts, DateTime now)
    {
        if (groups.ContainsKey(item.Fingerprint) || IsOther(item))
        {
            return item;
        }

        var source = item.Occurrence.Source;
        if (sourceCounts.GetValueOrDefault(source) >= _configuration.MaxDistinctErrorGroups)
        {
            return Fold(item, FoldReason.IssueCap);
        }

        if (source == ErrorSource.Client && !_clientIssueAdmissions.TryAdmit(now, _configuration.MaxNewClientIssuesPerMinute))
        {
            return Fold(item, FoldReason.NewIssueRate);
        }

        return item;
    }

    // Past a limit, a genuinely-new fingerprint collapses into {other} and stops surfacing as its own issue.
    private ResolvedOccurrence Fold(ResolvedOccurrence item, FoldReason reason)
    {
        var source = item.Occurrence.Source;

        // Warn once per source and reason per tick so this isn't silent (mirrors the adapter/endpoint CardinalityGuard).
        // Never an application's name: for a browser it is whatever the page sent (§1.2).
        if (_cardinalityCappedWarned.Add((source, reason)))
        {
            LogFold(source, reason);
        }

        return item with
        {
            Fingerprint = OtherFingerprint(source),
            ExceptionType = OtherToken,
            Title = OtherToken,
            Culprit = OtherToken,
        };
    }

    private void LogFold(ErrorSource source, FoldReason reason)
    {
        if (reason == FoldReason.NewIssueRate)
        {
            _logger.LogWarning(
                "More than {Limit} new client issues were opened in a minute; the rest of this minute's new browser errors are folding into the {{other}} issue. Raise MaxNewClientIssuesPerMinute or investigate the error diversity.",
                _configuration.MaxNewClientIssuesPerMinute);

            return;
        }

        _logger.LogWarning(
            "Error grouping hit the {Cap}-issue cap for source {Source}; new fingerprints are now folding into the {{other}} bucket and won't appear as distinct issues. Raise MaxDistinctErrorGroups or investigate the error diversity.",
            _configuration.MaxDistinctErrorGroups,
            source);
    }

    private void UpsertGroup(ResolvedOccurrence effective, bool isOther, List<ResolvedOccurrence> items, Dictionary<string, ErrorGroup> groups, Dictionary<ErrorSource, int> sourceCounts, DateTime now)
    {
        var occurrences = items.ConvertAll(x => x.Occurrence);
        var count = occurrences.Count;
        var lastSeen = occurrences.Max(x => x.Timestamp);
        var latest = occurrences.MaxBy(x => x.Timestamp)!;

        if (groups.TryGetValue(effective.Fingerprint, out var group))
        {
            group.Count += count;

            // Occurrences can arrive late: one older than the group's first sighting moves it (and its version) back.
            var earliestSeen = occurrences.MinBy(x => x.Timestamp)!;
            if (earliestSeen.Timestamp < group.FirstSeenAt)
            {
                group.FirstSeenAt = earliestSeen.Timestamp;
                group.FirstSeenVersion = earliestSeen.Version;
            }

            // An older one must not take the last version back. A browser's newest occurrence without a release does clear
            // it: the page no longer says which release it runs, and a server's version must not stand in for it.
            if (lastSeen >= group.LastSeenAt && (latest.Version is not null || group.Source == ErrorSource.Client))
            {
                group.LastSeenVersion = latest.Version;
            }

            if (lastSeen > group.LastSeenAt)
            {
                group.LastSeenAt = lastSeen;
                group.SampleTraceId = latest.TraceId;
                if (_configuration.CaptureErrorSamples)
                {
                    group.LastSample = BuildSample(latest);
                }
            }

            // Rolling recent-occurrences window: prepend this batch (newest first), re-cap to 10. Parse the
            // existing JSON defensively — a bad/foreign payload is treated as empty, never throws (§8.29).
            if (_configuration.CaptureErrorSamples)
            {
                var merged = BuildSampleEntries(occurrences);
                merged.AddRange(ParseSamples(group.RecentSamples));
                group.RecentSamples = SerializeSamples(merged);
            }

            group.ExpireAt = now + _configuration.ErrorGroupRetention;

            // Regression: a Resolved group re-opens only on an occurrence AFTER it was resolved (§8.29).
            if (group.Status == ErrorGroupStatus.Resolved && lastSeen > (group.StatusChangedAt ?? DateTime.MinValue))
            {
                group.Status = ErrorGroupStatus.Unresolved;
                group.StatusChangedAt = now;
                BufferRegression(group);
            }

            return;
        }

        var earliest = occurrences.MinBy(x => x.Timestamp)!;
        var created = new ErrorGroup
        {
            Fingerprint = effective.Fingerprint,
            Source = effective.Occurrence.Source,
            Kind = effective.Occurrence.Kind,
            ExceptionType = Trim(effective.ExceptionType, 512),
            Title = Trim(effective.Title, 512),
            Culprit = Trim(effective.Culprit, 512),
            StatusCode = effective.Occurrence.StatusCode,
            Application = effective.Occurrence.Application,
            FirstSeenAt = earliest.Timestamp,
            LastSeenAt = lastSeen,
            Count = count,
            LastSample = _configuration.CaptureErrorSamples ? BuildSample(latest) : null,
            SampleTraceId = latest.TraceId,
            FirstSeenVersion = earliest.Version,
            LastSeenVersion = latest.Version,
            Environment = latest.Environment,
            RecentSamples = _configuration.CaptureErrorSamples ? SerializeSamples(BuildSampleEntries(occurrences)) : null,
            Status = ErrorGroupStatus.Unresolved,
            ExpireAt = now + _configuration.ErrorGroupRetention,
        };

        _context.Set<ErrorGroup>().Add(created);
        groups[effective.Fingerprint] = created;

        // The {other} bucket itself never counts against the cap; real groups advance it so later new
        // fingerprints in the same tick still respect the limit.
        if (!isOther)
        {
            sourceCounts[created.Source] = sourceCounts.GetValueOrDefault(created.Source) + 1;
        }
    }

    private ResolvedOccurrence Resolve(ErrorOccurrence occurrence)
    {
        var fingerprint = ErrorFingerprint.ComputeForOccurrence(occurrence, [.. _configuration.InAppNamespaceDenylist]);
        if (occurrence.Kind == ErrorKind.StatusCode)
        {
            var type = $"HTTP {occurrence.StatusCode}";

            return new ResolvedOccurrence(occurrence, fingerprint, type, occurrence.Culprit, occurrence.Culprit);
        }

        var title = ErrorFingerprint.NormalizeMessage(occurrence.Message);

        return new ResolvedOccurrence(occurrence, fingerprint, occurrence.ExceptionType, title, occurrence.Culprit);
    }

    private void BufferRegression(ErrorGroup group)
    {
        _pendingRegressions.Add(new IssueRegressedEvent
        {
            Type = WarpEventType.IssueRegressed,
            Severity = WarpEventSeverity.Warning,
            TimestampUtc = _timeProvider.GetUtcNow().UtcDateTime,
            MachineName = Environment.MachineName,
            Application = group.Application,
            Message = $"Issue regressed: {group.ExceptionType} in {group.Culprit}",
            Fingerprint = group.Fingerprint,
            Source = group.Source,
            ExceptionType = group.ExceptionType,
            Culprit = group.Culprit,
        });
    }

    private static string OtherFingerprint(ErrorSource source)
        => ErrorFingerprint.Compute(source, OtherToken, OtherToken);

    // By fingerprint, never by the type's name: a browser can send an error named "{other}", which must take a place
    // like any other name.
    private static bool IsOther(ResolvedOccurrence item)
        => string.Equals(item.Fingerprint, OtherFingerprint(item.Occurrence.Source), StringComparison.Ordinal);

    private static string? BuildSample(ErrorOccurrence occurrence)
    {
        var sample = occurrence.Message ?? string.Empty;
        if (occurrence.Stack is { Length: > 0 } stack)
        {
            sample = sample.Length > 0 ? $"{sample}\n{stack}" : stack;
        }

        return sample.Length == 0 ? null : Trim(sample, 4096);
    }

    private static string Trim(string value, int max)
        => value.Length <= max ? value : value[..max];

    private static List<ErrorSampleEntry> BuildSampleEntries(List<ErrorOccurrence> occurrences)
        => [.. occurrences
            .OrderByDescending(x => x.Timestamp)
            .Take(MaxSamples)
            .Select(x =>
                new ErrorSampleEntry(x.TraceId, x.Timestamp, TrimMessage(x.Message), x.Version, x.JobId)),];

    private static List<ErrorSampleEntry> ParseSamples(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<ErrorSampleEntry>>(json, AggregatorSampleJson.Options) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? SerializeSamples(List<ErrorSampleEntry> entries)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        var capped = entries.Count > MaxSamples ? entries.GetRange(0, MaxSamples) : entries;
        var json = JsonSerializer.Serialize(capped, AggregatorSampleJson.Options);

        // Drop the oldest entries until the payload fits the soft length budget (~4000 chars).
        while (json.Length > MaxSamplesJsonLength && capped.Count > 1)
        {
            capped = capped.GetRange(0, capped.Count - 1);
            json = JsonSerializer.Serialize(capped, AggregatorSampleJson.Options);
        }

        return json;
    }

    private static string? TrimMessage(string? message)
        => message is null ? null : Trim(message, SampleMessageMax);

    private sealed record ResolvedOccurrence(ErrorOccurrence Occurrence, string Fingerprint, string ExceptionType, string Title, string Culprit);

    private sealed record SeenRelease(Guid GroupId, string Application, string Release, DateTime FirstSeenAt);

    // JobId is written only when set (a job occurrence from a 10.1 server or later), so other sources' entries keep
    // their shape and length; an entry stored before it, or by an older aggregator, reads with JobId null.
    private sealed record ErrorSampleEntry(
        Guid? TraceId,
        DateTime Timestamp,
        string? Message,
        string? Version,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? JobId = null);
}

/// <summary>Shared camelCase options for the <c>RecentSamples</c> JSON (§8.29) — non-generic to avoid a static field in a generic type (S2743).</summary>
internal static class AggregatorSampleJson
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}
