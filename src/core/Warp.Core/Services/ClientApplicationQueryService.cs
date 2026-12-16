using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// <see cref="IClientApplicationQueryService"/> over the stored client events and error groups. An application may hold
/// 100,000 wide rows, so each statement is either answered by an index alone or takes a bounded number of rows, and the
/// result says when a bound was reached: never group all of an application's rows by a column no index has (§8.27). An
/// error stored before the fingerprint column existed has none, so its issue is recomputed with the aggregator's function.
/// </summary>
internal sealed class ClientApplicationQueryService : IClientApplicationQueryService
{
    private const int PeriodHours = 24;
    private const int MaxCountedErrors = 10_000;
    private const int MaxLatestEvents = 3_000;
    private const int ReleaseSample = 1_000;
    private const int MaxIssues = 50;
    private const int MaxIssueEvents = 20;
    private const int MaxRows = 10;
    private const string FailedEvent = nameof(State.Failed);

    private static readonly TimeSpan Period = TimeSpan.FromHours(PeriodHours);

    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly List<string> _inAppDenylist;
    private readonly int _maxCountedErrors;
    private readonly int _maxLatestEvents;

    public ClientApplicationQueryService(DbContext context, TimeProvider timeProvider, IOptions<WarpConfiguration> configuration, int maxCountedErrors = MaxCountedErrors, int maxLatestEvents = MaxLatestEvents)
    {
        _context = context;
        _timeProvider = timeProvider;
        _maxCountedErrors = maxCountedErrors;
        _maxLatestEvents = maxLatestEvents;
        _inAppDenylist = [.. configuration.Value.InAppNamespaceDenylist];
    }

    public async Task<ClientApplicationOverviewModel?> GetOverview(string application, CancellationToken ct = default)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        application = await FindStoredNameAsync(application, ct);
        var oldest = await Events(application)
            .OrderBy(x => x.Timestamp)
            .Select(x => (DateTime?)x.Timestamp)
            .FirstOrDefaultAsync(ct);

        if (oldest is null)
        {
            return null;
        }

        var currentFrom = now - Period;
        var previousFrom = currentFrom - Period;
        var hourly = await LoadHourlyCountsAsync(application, currentFrom, ct);
        var recent = await LoadErrorRowsAsync(application, _maxCountedErrors + 1, ct);
        var errorCountsAreCapped = recent.Count > _maxCountedErrors && recent[^1].Timestamp > previousFrom;

        // A capped read knows the errors only from its oldest one on.
        var errorsFrom = errorCountsAreCapped ? recent[^1].Timestamp : previousFrom;
        var compared = recent
            .Take(_maxCountedErrors)
            .Where(x => x.Timestamp >= previousFrom)
            .ToList();

        // The period starts within an hour, so it touches one clock hour more than it is long.
        var currentHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        var hours = Enumerable.Range(-PeriodHours, PeriodHours + 1)
            .Select(x => currentHour.AddHours(x))
            .ToList();
        var (errors, errorsAreCapped) = await ResolveIssuesAsync(application, recent, ct);
        var latest = await LoadLatestEventsAsync(application, ct);
        var releases = BuildReleases(latest, compared);
        var (issues, issueCount) = await LoadIssuesAsync(application, errors, releases, hours, now, ct);
        var lastDay = latest.FindAll(x => x.Timestamp >= currentFrom);
        var latestAreCapped = latest.Count == _maxLatestEvents && lastDay.Count == latest.Count;
        var requests = BuildStoredRequests(lastDay);

        return new ClientApplicationOverviewModel
        {
            Application = application,
            Current = await LoadPeriodAsync(application, currentFrom, now.AddDays(1), hourly.Sum(x => x.Count), compared, ct),
            Previous = oldest <= previousFrom && errorsFrom <= previousFrom
                ? await LoadPeriodAsync(application, previousFrom, currentFrom, eventCount: null, compared, ct)
                : null,
            Hours = BuildHours(hours, hourly, compared.FindAll(x => x.Timestamp >= currentFrom)),
            Issues = issues,
            IssueCount = issueCount,
            Releases =
            [
                .. releases.Select(x =>
                    new ClientReleaseModel
                    {
                        Release = x.Release,
                        IsCurrent = x.IsCurrent,
                        LastSeenAt = x.LastSeenAt,
                        ErrorCount = x.ErrorCount,
                        SessionsWithErrors = x.SessionsWithErrors,
                        NewIssueCount = issues.Count(y => string.Equals(y.FirstRelease, x.Release, StringComparison.Ordinal)),
                    }),
            ],
            Vitals = BuildVitals(lastDay),
            Requests = BuildRequests(requests),
            ServerFailures = await LoadServerFailuresAsync(requests, ct),
            ErrorSessions = await LoadErrorSessionsAsync(errors, ct),
            ErrorsAreCapped = errorsAreCapped,
            ErrorCountsAreCapped = errorCountsAreCapped,
            LatestEventsAreCapped = latestAreCapped,
        };
    }

    public async Task<IReadOnlyList<ClientIssueEventModel>> GetIssueEvents(string application, string fingerprint, CancellationToken ct = default)
    {
        application = await FindStoredNameAsync(application, ct);
        var stored = await SelectIssueEvents(Events(application)
                .Where(x => x.Fingerprint == fingerprint)
                .OrderByDescending(x => x.Timestamp)
                .Take(MaxIssueEvents))
            .ToListAsync(ct);

        // Also when the page is full: by the browsers' clocks, an error from before the column can be newer than one after it.
        var older = await ClientErrorFingerprints.LoadMissingAsync(_context, application, _inAppDenylist, ct);
        var ids = older
            .Where(x => string.Equals(x.Value, fingerprint, StringComparison.Ordinal))
            .Select(x => x.Key)
            .ToList();
        if (ids.Count == 0)
        {
            return stored;
        }

        var recomputed = await SelectIssueEvents(_context.Set<ClientEventLog>()
                .AsNoTracking()
                .Where(x => EF.Parameter(ids).Contains(x.Id))
                .OrderByDescending(x => x.Timestamp)
                .Take(MaxIssueEvents))
            .ToListAsync(ct);

        return
        [
            .. stored
                .Concat(recomputed)
                .OrderByDescending(x => x.Timestamp)
                .Take(MaxIssueEvents),
        ];
    }

    private static IQueryable<ClientIssueEventModel> SelectIssueEvents(IQueryable<ClientEventLog> events)
        => events.Select(x =>
            new ClientIssueEventModel
            {
                Id = x.Id,
                Timestamp = x.Timestamp,
                Message = x.Message,
                Url = x.Url,
                Release = x.Release,
                SessionId = x.SessionId,
                RelatedTraceId = x.TraceId,
            });

    // A browser's clock may be five minutes ahead: an event past the current hour counts in it, so the hours add up to the
    // period's totals.
    private static List<ClientHourModel> BuildHours(List<DateTime> hours, List<HourCount> events, List<RecentError> errors)
    {
        var last = hours.Count - 1;
        var eventsByHour = events.ToLookup(
            x => hours.FindIndex(y => y.Day == x.Day && y.Hour == x.Hour) is var index and >= 0 ? index : last,
            x => x.Count);
        var errorsByHour = errors.ToLookup(x => hours.FindLastIndex(y => y <= x.Timestamp));

        return
        [
            .. hours.Select((x, i) =>
                new ClientHourModel
                {
                    Hour = x,
                    Errors = errorsByHour[i].Count(),
                    Events = eventsByHour[i].Sum(),
                }),
        ];
    }

    private static List<ClientRequestStatModel> BuildRequests(List<StoredRequest> requests)
    {
        return
        [
            .. requests
                .GroupBy(x => (x.Method, x.Path))
                .Select(x =>
                    new ClientRequestStatModel
                    {
                        Method = x.Key.Method,
                        Path = x.Key.Path,
                        Count = x.Count(),
                        FailedCount = x.Count(y => y.HasFailed),
                        P75Ms = P75(x.Select(y => y.DurationMs)),
                        LastFailedTraceId = x
                            .Where(y => y.HasFailed)
                            .Select(y => y.TraceId)
                            .FirstOrDefault(y => y is not null),
                    })
                .OrderByDescending(x => x.FailedCount)
                .ThenByDescending(x => x.P75Ms)
                .Take(MaxRows),
        ];
    }

    // From the latest events and the errors already read. The first event of a release would take reading every row.
    private static List<ReleaseRow> BuildReleases(List<LatestEvent> latest, List<RecentError> recent)
    {
        var events = latest
            .Take(ReleaseSample)
            .ToLookup(x => x.Release ?? string.Empty, x => x.Timestamp, StringComparer.Ordinal);
        var errors = recent.ToLookup(x => x.Release ?? string.Empty, StringComparer.Ordinal);
        var current = events
            .Where(x => x.Key.Length > 0)
            .OrderByDescending(x => x.Count())
            .ThenByDescending(x => x.Max())
            .Select(x => x.Key)
            .FirstOrDefault();

        return
        [
            .. events
                .Select(x => x.Key)
                .Union(errors.Select(x => x.Key), StringComparer.Ordinal)
                .Where(x => x.Length > 0)
                .Select(x => new ReleaseRow(
                    x,
                    string.Equals(x, current, StringComparison.Ordinal),
                    events[x].Concat(errors[x].Select(y => y.Timestamp)).Max(),
                    errors[x].Count(),
                    CountSessions(errors[x])))
                .OrderByDescending(x => x.IsCurrent)
                .ThenByDescending(x => x.LastSeenAt)
                .Take(MaxRows),
        ];
    }

    private static List<ClientVitalStatModel> BuildVitals(List<LatestEvent> events)
    {
        return
        [
            .. events
                .Where(x => x.Type == ClientEventType.Vital)
                .Where(x => x.Name is not null && ClientEventCardinality.KnownVitals.Contains(x.Name))
                .Where(x => x.Value is not null)
                .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(x =>
                    new ClientVitalStatModel
                    {
                        Name = x.Key.ToUpperInvariant(),
                        SampleCount = x.Count(),
                        AvgValue = x.Average(y => y.Value!.Value),
                        P75Value = P75(x.Select(y => y.Value!.Value)),
                    }),
        ];
    }

    private static List<StoredRequest> BuildStoredRequests(List<LatestEvent> events)
    {
        return
        [
            .. events
                .Where(x => x.Type == ClientEventType.Request)
                .Select(x => new StoredRequest(
                    x.Name ?? "GET",
                    ErrorFingerprint.NormalizeMessage(x.Url),
                    x.Value ?? 0,
                    IsFailed(x.Properties),
                    x.TraceId,
                    x.SessionId)),
        ];
    }

    private static int CountSessions(IEnumerable<RecentError> errors)
        => errors
            .Where(x => x.SessionId is not null)
            .Select(x => x.SessionId)
            .Distinct(StringComparer.Ordinal)
            .Count();

    // The nearest-rank 75th percentile, the one the Core Web Vitals thresholds are defined on.
    private static double P75(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();

        return sorted[(int)Math.Ceiling(0.75 * sorted.Count) - 1];
    }

    // The script sends the response status as a property, 0 when there was no response. It is browser input: a status that
    // cannot be read is not a failure.
    private static bool IsFailed(string? properties)
    {
        if (string.IsNullOrEmpty(properties))
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(properties);

            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.Number
                && status.TryGetInt32(out var code)
                && code is 0 or >= 500;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private IQueryable<ClientEventLog> Events(string application)
    {
        return _context.Set<ClientEventLog>()
            .AsNoTracking()
            .Where(x => x.Application == application);
    }

    // The counter keys hold the stored spelling too.
    private async Task<string> FindStoredNameAsync(string application, CancellationToken ct)
        => await ClientApplicationReader.FindStoredName(_context, application, ct) ?? application;

    // Day and hour alone name an hour within these 25, and each date part costs the database a conversion per row.
    private async Task<List<HourCount>> LoadHourlyCountsAsync(string application, DateTime from, CancellationToken ct)
    {
        var rows = await Events(application)
            .Where(x => x.Timestamp >= from)
            .GroupBy(x => new { x.Timestamp.Day, x.Timestamp.Hour })
            .Select(x => new { x.Key.Day, x.Key.Hour, Count = x.Count() })
            .ToListAsync(ct);

        return rows.ConvertAll(x => new HourCount(x.Day, x.Hour, x.Count));
    }

    // The newest errors without their wide columns, and without a time bound: the caller says what it covers.
    private async Task<List<RecentError>> LoadErrorRowsAsync(string application, int take, CancellationToken ct)
    {
        var rows = await Events(application)
            .Where(x => x.Type == ClientEventType.Error)
            .OrderByDescending(x => x.Timestamp)
            .Take(take)
            .Select(x => new { x.Id, x.Timestamp, x.SessionId, x.Release, x.Fingerprint })
            .ToListAsync(ct);

        return rows.ConvertAll(x => new RecentError(x.Id, x.Timestamp, x.SessionId, x.Release, x.Fingerprint));
    }

    // One read for the vitals, the requests and the releases. Filtering it by type makes SQL Server walk the type index
    // and look up every other application's rows.
    private async Task<List<LatestEvent>> LoadLatestEventsAsync(string application, CancellationToken ct)
    {
        var rows = await Events(application)
            .OrderByDescending(x => x.Timestamp)
            .Take(_maxLatestEvents)
            .Select(x =>
                new
                {
                    x.Type,
                    x.Timestamp,
                    x.Name,
                    x.Url,
                    x.Value,
                    Properties = x.Type == ClientEventType.Request ? x.Properties : null,
                    x.TraceId,
                    x.SessionId,
                    x.Release,
                })
            .ToListAsync(ct);

        return rows.ConvertAll(x => new LatestEvent(x.Type, x.Timestamp, x.Name, x.Url, x.Value, x.Properties, x.TraceId, x.SessionId, x.Release));
    }

    private async Task<ClientPeriodModel> LoadPeriodAsync(string application, DateTime from, DateTime to, int? eventCount, List<RecentError> recent, CancellationToken ct)
    {
        var period = Events(application)
            .Where(x => x.Timestamp >= from)
            .Where(x => x.Timestamp < to);
        var events = eventCount ?? await period.CountAsync(ct);
        var sessions = await CountSessionsAsync(period, ct);

        // By the database too, not from the errors read: the two counts are compared, and whether two session ids are the
        // same depends on its collation. It also makes this one exact when that read is capped.
        // Two statements, two snapshots: a session that arrives between them is counted only by the second.
        var sessionsWithErrors = Math.Min(sessions, await CountSessionsAsync(period.Where(x => x.Type == ClientEventType.Error), ct));
        var errors = recent.FindAll(x => x.Timestamp >= from && x.Timestamp < to);

        return new ClientPeriodModel
        {
            ErrorCount = errors.Count,
            EventCount = events,
            ErrorRate = events > 0 ? (double)errors.Count / events : 0,
            SessionCount = sessions,
            SessionsWithErrors = sessionsWithErrors,
        };
    }

    private static Task<int> CountSessionsAsync(IQueryable<ClientEventLog> events, CancellationToken ct)
        => events
            .Where(x => x.SessionId != null)
            .Select(x => x.SessionId)
            .Distinct()
            .CountAsync(ct);

    private async Task<(List<StoredError> Errors, bool AreCapped)> ResolveIssuesAsync(string application, List<RecentError> recent, CancellationToken ct)
    {
        var counted = recent
            .Take(_maxCountedErrors)
            .ToList();
        var missing = counted
            .Where(x => x.Fingerprint is null)
            .Select(x => x.Id)
            .ToList();
        var ids = missing
            .Take(ClientErrorFingerprints.MaxRecomputed)
            .ToList();
        var recomputed = ids.Count == 0
            ? []
            : await ClientErrorFingerprints.RecomputeAsync(
                _context.Set<ClientEventLog>()
                    .AsNoTracking()
                    .Where(x => EF.Parameter(ids).Contains(x.Id)),
                application,
                _inAppDenylist,
                ct);

        var errors = counted
            .Select(x => new { Row = x, Fingerprint = x.Fingerprint ?? recomputed.GetValueOrDefault(x.Id) })
            .Where(x => x.Fingerprint is not null)
            .Select(x => new StoredError(
                x.Row.Id,
                x.Fingerprint!,
                x.Row.Timestamp,
                x.Row.SessionId,
                string.IsNullOrEmpty(x.Row.Release) ? null : x.Row.Release))
            .ToList();

        return (errors, recent.Count > _maxCountedErrors || missing.Count > ClientErrorFingerprints.MaxRecomputed);
    }

    private async Task<IReadOnlyList<ClientErrorSessionModel>> LoadErrorSessionsAsync(List<StoredError> errors, CancellationToken ct)
    {
        var sessions = errors
            .Where(x => x.SessionId is not null)
            .GroupBy(x => x.SessionId!, StringComparer.Ordinal)
            .Take(MaxRows)
            .Select(x => new { SessionId = x.Key, Count = x.Count(), Last = x.First() })
            .ToList();

        if (sessions.Count == 0)
        {
            return [];
        }

        var ids = sessions.ConvertAll(x => x.Last.Id);
        var names = await _context.Set<ClientEventLog>()
            .AsNoTracking()
            .Where(x => EF.Parameter(ids).Contains(x.Id))
            .Select(x => new { x.Id, x.Name })
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);

        return sessions.ConvertAll(x =>
            new ClientErrorSessionModel
            {
                SessionId = x.SessionId,
                ErrorCount = x.Count,
                LastErrorAt = x.Last.Timestamp,
                LastError = names.GetValueOrDefault(x.Last.Id) ?? "Error",
                Release = x.Last.Release,
            });
    }

    private async Task<(List<ClientIssueModel> Issues, int Total)> LoadIssuesAsync(
        string application,
        List<StoredError> errors,
        List<ReleaseRow> releases,
        List<DateTime> hours,
        DateTime now,
        CancellationToken ct)
    {
        var stored = errors.ToLookup(x => x.Fingerprint, StringComparer.Ordinal);

        // The Issues list's own rule: the overview links to it, so both must hold the same issues.
        var unresolved = _context.Set<ErrorGroup>()
            .AsNoTracking()
            .Where(x => x.Source == ErrorSource.Client)
            .Where(x => x.Status == ErrorGroupStatus.Unresolved);
        var query = await ErrorGroupApplicationFilter.ApplyAsync(_context, unresolved, application, application, _inAppDenylist, ct);

        var total = await query.CountAsync(ct);
        var groups = await query
            .OrderByDescending(x => x.LastSeenAt)
            .Take(MaxIssues)
            .Select(x =>
                new
                {
                    x.Id,
                    x.Fingerprint,
                    x.ExceptionType,
                    x.Title,
                    x.Culprit,
                    x.FirstSeenAt,
                    x.LastSeenAt,
                    x.Count,
                    x.Status,
                    x.StatusChangedAt,
                })
            .ToListAsync(ct);

        var trends = await LoadTrendsAsync(application, groups.ConvertAll(x => x.Fingerprint), hours, ct);
        var groupIds = groups.ConvertAll(x => x.Id);
        var firstSeen = (await _context.Set<ErrorGroupRelease>()
                .AsNoTracking()
                .Where(x => EF.Parameter(groupIds).Contains(x.ErrorGroupId))
                .Where(x => x.Application == application)
                .Select(x => new { x.ErrorGroupId, x.Release, x.FirstSeenAt })
                .ToListAsync(ct))
            .ToLookup(x => x.ErrorGroupId);
        var currentRelease = releases.Count > 1 ? releases.Find(x => x.IsCurrent)?.Release : null;

        var issues = groups.ConvertAll(x =>
        {
            var own = stored[x.Fingerprint].ToList();
            var trend = hours.ConvertAll(y => trends.GetValueOrDefault(ErrorGroupKeys.HourlyAppKey(x.Fingerprint, application, y)));

            // A release is the first one only if it was seen with the group's first occurrence: in the recorded releases, or
            // for a group older than those, while that occurrence is still among the stored errors.
            var firstSeenBy = x.FirstSeenAt.AddMilliseconds(1);
            var firstRelease = firstSeen[x.Id]
                .Where(y => y.FirstSeenAt <= firstSeenBy)
                .Select(y => y.Release)
                .FirstOrDefault()
                ?? own.FindLast(y => y.Timestamp <= firstSeenBy)?.Release;

            return new ClientIssueModel
            {
                Fingerprint = x.Fingerprint,
                ExceptionType = x.ExceptionType,
                Title = x.Title,
                Culprit = x.Culprit,
                FirstSeenAt = x.FirstSeenAt,
                LastSeenAt = x.LastSeenAt,
                Count = x.Count,
                RecentCount = trend.Sum(),
                Trend = trend,
                IsNew = ErrorGroupFlags.IsNew(x.FirstSeenAt, now),
                IsRegressed = ErrorGroupFlags.IsRegressed(x.Status, x.StatusChangedAt),
                SessionsAffected = own
                    .Where(y => y.SessionId is not null)
                    .Select(y => y.SessionId)
                    .Distinct(StringComparer.Ordinal)
                    .Count(),
                FirstRelease = firstRelease,
                IsNewInCurrentRelease = firstRelease is not null && string.Equals(firstRelease, currentRelease, StringComparison.Ordinal),
                LastEventId = own.Count > 0 ? own[0].Id : null,
                LastSessionId = own.Count > 0 ? own[0].SessionId : null,
            };
        });

        return (issues, total);
    }

    private async Task<Dictionary<string, long>> LoadTrendsAsync(string application, List<string> fingerprints, List<DateTime> hours, CancellationToken ct)
    {
        var keys = fingerprints
            .SelectMany(x => hours.Select(y => ErrorGroupKeys.HourlyAppKey(x, application, y)))
            .ToList();

        // One parameter for the whole list: a parameter per key makes SQL Server compile a new statement (§8.35).
        return await _context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => EF.Parameter(keys).Contains(x.Key))
            .Select(x => new { x.Key, x.Value })
            .ToDictionaryAsync(x => x.Key, x => x.Value, StringComparer.Ordinal, ct);
    }

    private async Task<IReadOnlyList<ClientServerFailureModel>> LoadServerFailuresAsync(List<StoredRequest> requests, CancellationToken ct)
    {
        // Every traced request, the failed ones first: a job can also fail behind a request that succeeded.
        var sessionByTrace = requests
            .Where(x => x.TraceId is not null)
            .OrderByDescending(x => x.HasFailed)
            .DistinctBy(x => x.TraceId)
            .ToDictionary(x => x.TraceId!.Value, x => x.SessionId);

        if (sessionByTrace.Count == 0)
        {
            return [];
        }

        var traceIds = sessionByTrace.Keys
            .Select(x => (Guid?)x)
            .ToList();

        var calls = await _context.Set<EndpointCallLog>()
            .AsNoTracking()
            .Where(x => EF.Parameter(traceIds).Contains(x.TraceId))
            .Where(x => x.Outcome == AdapterCallOutcome.Failed)
            .OrderByDescending(x => x.Timestamp)
            .Take(MaxRows)
            .Select(x => new { x.Method, x.RouteTemplate, x.ExceptionType, x.Application, x.Timestamp, TraceId = x.TraceId!.Value })
            .ToListAsync(ct);

        var jobs = await LoadFailedJobsAsync(traceIds, ct);

        var issueOf = calls
            .DistinctBy(x => (x.Method, x.RouteTemplate, x.ExceptionType))
            .ToDictionary(
                x => (x.Method, x.RouteTemplate, x.ExceptionType),
                x => ErrorFingerprint.ComputeForOccurrence(
                    ErrorOccurrenceFactory.FromError(ErrorSource.Endpoint, x.ExceptionType, message: null, stack: null, $"{x.Method} {x.RouteTemplate}", x.TraceId, x.Application, x.Timestamp),
                    _inAppDenylist));

        var fingerprints = issueOf.Values.ToList();
        var known = await _context.Set<ErrorGroup>()
            .AsNoTracking()
            .Where(x => EF.Parameter(fingerprints).Contains(x.Fingerprint))
            .Select(x => x.Fingerprint)
            .ToListAsync(ct);

        var failedCalls = calls.Select(x =>
            new ClientServerFailureModel
            {
                Source = ErrorSource.Endpoint,
                Name = $"{x.Method} {x.RouteTemplate}",
                Application = x.Application,
                Timestamp = x.Timestamp,
                TraceId = x.TraceId,
                IssueFingerprint = known.Find(y => string.Equals(y, issueOf[(x.Method, x.RouteTemplate, x.ExceptionType)], StringComparison.Ordinal)),
                SessionId = sessionByTrace[x.TraceId],
            });

        var failedJobs = jobs.Select(x =>
            new ClientServerFailureModel
            {
                Source = ErrorSource.Job,
                Name = x.Type ?? "Job",
                Application = x.Application,
                Timestamp = x.FailedAt,
                TraceId = x.TraceId,
                JobId = x.Id,
                IsRetrying = x.IsRetrying,
                SessionId = sessionByTrace[x.TraceId],
            });

        return
        [
            .. failedCalls
                .Concat(failedJobs)
                .OrderByDescending(x => x.Timestamp)
                .Take(MaxRows),
        ];
    }

    // The jobs that failed, and those that failed an attempt and are not finished: one that succeeded in the end is no failure
    // to look into. By the time of the latest failure: a scheduled, retried or requeued job was created long before. The log
    // of a failed job may be gone, and then its creation is all that is known. Finished jobs are left out before the join, so
    // the log is read, by its (JobId, EventType, Timestamp) index, for few jobs.
    private async Task<List<FailedJob>> LoadFailedJobsAsync(List<Guid?> traceIds, CancellationToken ct)
    {
        var failures = _context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.EventType == FailedEvent);

        var latest = await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => EF.Parameter(traceIds).Contains(x.TraceId))
            .Where(x => x.Kind == JobKind.Job)
            .Where(x => x.CurrentState != State.Completed)
            .Where(x => x.CurrentState != State.Deleted)
            .LeftJoin(failures, x => x.Id, x => x.JobId, (x, y) => new { x.Id, x.CreateTime, x.CurrentState, FailedAt = (DateTime?)y!.Timestamp })
            .Where(x => x.CurrentState == State.Failed || x.FailedAt != null)
            .GroupBy(x => new { x.Id, x.CreateTime, x.CurrentState })
            .Select(x => new { x.Key.Id, x.Key.CurrentState, FailedAt = x.Max(y => y.FailedAt) ?? x.Key.CreateTime })
            .OrderByDescending(x => x.FailedAt)
            .Take(MaxRows)
            .ToListAsync(ct);

        var ids = latest.ConvertAll(x => x.Id);
        var jobs = await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => EF.Parameter(ids).Contains(x.Id))
            .Select(x => new { x.Id, x.Type, x.Application, x.TraceId })
            .ToDictionaryAsync(x => x.Id, ct);

        // A job deleted between the two reads is left out.
        return
        [
            .. latest
                .Where(x => jobs.ContainsKey(x.Id))
                .Select(x => new FailedJob(x.Id, jobs[x.Id].Type, jobs[x.Id].Application, jobs[x.Id].TraceId!.Value, x.FailedAt, x.CurrentState != State.Failed)),
        ];
    }

    private sealed record FailedJob(Guid Id, string? Type, string? Application, Guid TraceId, DateTime FailedAt, bool IsRetrying);

    private sealed record HourCount(int Day, int Hour, int Count);

    private sealed record LatestEvent(ClientEventType Type, DateTime Timestamp, string? Name, string? Url, double? Value, string? Properties, Guid? TraceId, string? SessionId, string? Release);

    private sealed record RecentError(Guid Id, DateTime Timestamp, string? SessionId, string? Release, string? Fingerprint);

    private sealed record ReleaseRow(string Release, bool IsCurrent, DateTime LastSeenAt, int ErrorCount, int SessionsWithErrors);

    private sealed record StoredRequest(string Method, string Path, double DurationMs, bool HasFailed, Guid? TraceId, string? SessionId);

    private sealed record StoredError(Guid Id, string Fingerprint, DateTime Timestamp, string? SessionId, string? Release);
}
