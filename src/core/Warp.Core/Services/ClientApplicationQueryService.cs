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
/// <see cref="IClientApplicationQueryService"/> over the stored client events and error groups. Counts are grouped in the
/// database over one application's range of the <c>(Application, Timestamp)</c> index, whose size
/// <c>ClientEventLogRetentionCount</c> bounds; reads that need single rows take the newest few thousand and say so. A
/// browser error carries no stored fingerprint, so its issue is recomputed with the aggregator's own function.
/// </summary>
internal sealed class ClientApplicationQueryService : IClientApplicationQueryService
{
    private const int PeriodHours = 24;
    private const int MaxErrors = 1_000;
    private const int MaxVitals = 5_000;
    private const int MaxRequests = 5_000;
    private const int MaxLookups = 200;
    private const int MaxIssues = 50;
    private const int MaxIssueEvents = 20;
    private const int MaxRows = 10;

    // Statistic keys per statement, well under SQL Server's parameter limit.
    private const int KeyChunk = 500;

    private static readonly TimeSpan Period = TimeSpan.FromHours(PeriodHours);

    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly List<string> _inAppDenylist;

    public ClientApplicationQueryService(DbContext context, TimeProvider timeProvider, IOptions<WarpConfiguration> configuration)
    {
        _context = context;
        _timeProvider = timeProvider;
        _inAppDenylist = [.. configuration.Value.InAppNamespaceDenylist];
    }

    public async Task<ClientApplicationOverviewModel?> GetOverview(string application, CancellationToken ct = default)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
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
        var counts = await LoadCountsAsync(application, previousFrom, currentFrom, ct);
        var sessions = await LoadSessionsAsync(application, previousFrom, currentFrom, ct);

        var currentHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        var hours = Enumerable.Range(0, PeriodHours)
            .Select(x => currentHour.AddHours(x - PeriodHours + 1))
            .ToList();

        var errors = await LoadErrorsAsync(application, ct);
        var releases = await LoadReleasesAsync(application, ct);
        var (issues, issueCount) = await LoadIssuesAsync(application, errors, releases, hours, now, ct);
        var requests = await LoadRequestsAsync(application, currentFrom, ct);

        return new ClientApplicationOverviewModel
        {
            Application = application,
            Current = BuildPeriod(counts, sessions, isCurrent: true),
            Previous = oldest <= previousFrom ? BuildPeriod(counts, sessions, isCurrent: false) : null,
            Hours =
            [
                .. hours.Select(x =>
                    new ClientHourModel
                    {
                        Hour = x,
                        Errors = counts.Where(y => y.Hour == x && y.Type == ClientEventType.Error).Sum(y => y.Count),
                        Events = counts.Where(y => y.Hour == x && y.Type != ClientEventType.Request).Sum(y => y.Count),
                    }),
            ],
            Issues = issues,
            IssueCount = issueCount,
            Releases =
            [
                .. releases.Select(x =>
                    new ClientReleaseModel
                    {
                        Release = x.Release,
                        FirstSeenAt = x.FirstSeenAt,
                        LastSeenAt = x.LastSeenAt,
                        ErrorCount = x.ErrorCount,
                        SessionCount = x.SessionCount,
                        SessionsWithErrors = x.SessionsWithErrors,
                        NewIssueCount = issues.Count(y => string.Equals(y.FirstRelease, x.Release, StringComparison.Ordinal)),
                    }),
            ],
            Vitals = await LoadVitalsAsync(application, currentFrom, ct),
            Requests = BuildRequests(requests),
            ServerFailures = await LoadServerFailuresAsync(requests, ct),
            ErrorSessions = BuildErrorSessions(errors),
            ErrorsAreCapped = errors.Count == MaxErrors,
            RequestsAreCapped = requests.Count == MaxRequests,
        };
    }

    public async Task<IReadOnlyList<ClientIssueEventModel>> GetIssueEvents(string application, string fingerprint, CancellationToken ct = default)
    {
        var errors = await LoadErrorsAsync(application, ct);

        return
        [
            .. errors
                .Where(x => string.Equals(x.Fingerprint, fingerprint, StringComparison.Ordinal))
                .Take(MaxIssueEvents)
                .Select(x =>
                    new ClientIssueEventModel
                    {
                        Id = x.Id,
                        Timestamp = x.Timestamp,
                        Message = x.Message,
                        Url = x.Url,
                        Release = x.Release,
                        SessionId = x.SessionId,
                    }),
        ];
    }

    private static ClientPeriodModel BuildPeriod(List<HourCount> counts, List<SessionCount> sessions, bool isCurrent)
    {
        var period = counts
            .Where(x => x.IsCurrent == isCurrent)
            .Where(x => x.Type != ClientEventType.Request)
            .ToList();
        var events = period.Sum(x => x.Count);
        var errors = period.Where(x => x.Type == ClientEventType.Error).Sum(x => x.Count);
        var session = sessions.Find(x => x.IsCurrent == isCurrent);

        return new ClientPeriodModel
        {
            ErrorCount = errors,
            EventCount = events,
            ErrorRate = events > 0 ? (double)errors / events : 0,
            SessionCount = session?.Sessions ?? 0,
            SessionsWithErrors = session?.WithErrors ?? 0,
        };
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

    private static List<ClientErrorSessionModel> BuildErrorSessions(List<StoredError> errors)
    {
        return
        [
            .. errors
                .Where(x => x.SessionId is not null)
                .GroupBy(x => x.SessionId!, StringComparer.Ordinal)
                .Take(MaxRows)
                .Select(x =>
                    new ClientErrorSessionModel
                    {
                        SessionId = x.Key,
                        ErrorCount = x.Count(),
                        LastErrorAt = x.First().Timestamp,
                        LastError = x.First().ExceptionType,
                        Release = x.First().Release,
                    }),
        ];
    }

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

    private async Task<List<HourCount>> LoadCountsAsync(string application, DateTime previousFrom, DateTime currentFrom, CancellationToken ct)
    {
        var rows = await Events(application)
            .Where(x => x.Timestamp >= previousFrom)
            .GroupBy(x => new { x.Timestamp.Year, x.Timestamp.Month, x.Timestamp.Day, x.Timestamp.Hour, x.Type, IsCurrent = x.Timestamp >= currentFrom })
            .Select(x => new { x.Key, Count = x.Count() })
            .ToListAsync(ct);

        return rows.ConvertAll(x => new HourCount(
            new DateTime(x.Key.Year, x.Key.Month, x.Key.Day, x.Key.Hour, 0, 0, DateTimeKind.Utc),
            x.Key.Type,
            x.Key.IsCurrent,
            x.Count));
    }

    private async Task<List<SessionCount>> LoadSessionsAsync(string application, DateTime previousFrom, DateTime currentFrom, CancellationToken ct)
    {
        var rows = await Events(application)
            .Where(x => x.Timestamp >= previousFrom)
            .Where(x => x.SessionId != null)
            .GroupBy(x => new { x.SessionId, IsCurrent = x.Timestamp >= currentFrom })
            .Select(x => new { x.Key.IsCurrent, Errors = x.Count(y => y.Type == ClientEventType.Error) })
            .GroupBy(x => x.IsCurrent)
            .Select(x => new { IsCurrent = x.Key, Sessions = x.Count(), WithErrors = x.Count(y => y.Errors > 0) })
            .ToListAsync(ct);

        return rows.ConvertAll(x => new SessionCount(x.IsCurrent, x.Sessions, x.WithErrors));
    }

    private async Task<List<StoredError>> LoadErrorsAsync(string application, CancellationToken ct)
    {
        var rows = await Events(application)
            .Where(x => x.Type == ClientEventType.Error)
            .OrderByDescending(x => x.Timestamp)
            .Take(MaxErrors)
            .Select(x =>
                new
                {
                    x.Id,
                    x.Name,
                    x.Message,
                    x.Stack,
                    x.Url,
                    x.Timestamp,
                    x.SessionId,
                    x.Release,
                })
            .ToListAsync(ct);

        return rows.ConvertAll(x =>
        {
            // Through the factory the flusher uses, so the same truncated text reaches the fingerprint.
            var occurrence = ErrorOccurrenceFactory.FromError(
                ErrorSource.Client,
                x.Name,
                x.Message,
                x.Stack,
                x.Url ?? string.Empty,
                traceId: null,
                application,
                x.Timestamp);

            return new StoredError(
                x.Id,
                ErrorFingerprint.ComputeForOccurrence(occurrence, _inAppDenylist),
                occurrence.ExceptionType,
                x.Message,
                x.Url,
                x.Timestamp,
                x.SessionId,
                string.IsNullOrEmpty(x.Release) ? null : x.Release);
        });
    }

    private async Task<List<ReleaseRow>> LoadReleasesAsync(string application, CancellationToken ct)
    {
        var rows = await Events(application)
            .Where(x => x.Release != null)
            .Where(x => x.Release != string.Empty)
            .GroupBy(x => x.Release!)
            .Select(x =>
                new
                {
                    Release = x.Key,
                    FirstSeenAt = x.Min(y => y.Timestamp),
                    LastSeenAt = x.Max(y => y.Timestamp),
                    ErrorCount = x.Count(y => y.Type == ClientEventType.Error),
                    SessionCount = x.Select(y => y.SessionId).Distinct().Count(),
                    SessionsWithErrors = x.Where(y => y.Type == ClientEventType.Error).Select(y => y.SessionId).Distinct().Count(),
                })
            .OrderByDescending(x => x.FirstSeenAt)
            .Take(MaxRows)
            .ToListAsync(ct);

        return rows.ConvertAll(x => new ReleaseRow(x.Release, x.FirstSeenAt, x.LastSeenAt, x.ErrorCount, x.SessionCount, x.SessionsWithErrors));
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

        // A group carries the application that had it first. The stored errors name the ones this application shares.
        var fingerprints = stored
            .Select(x => x.Key)
            .Take(MaxLookups)
            .ToList();

        var query = _context.Set<ErrorGroup>()
            .AsNoTracking()
            .Where(x => x.Source == ErrorSource.Client)
            .Where(x => x.Status == ErrorGroupStatus.Unresolved)
            .Where(x => x.Application == application || fingerprints.Contains(x.Fingerprint));

        var total = await query.CountAsync(ct);
        var groups = await query
            .OrderByDescending(x => x.LastSeenAt)
            .Take(MaxIssues)
            .Select(x =>
                new
                {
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
        var latestRelease = releases.Count > 1 ? releases[0].Release : null;

        var issues = groups.ConvertAll(x =>
        {
            var own = stored[x.Fingerprint].ToList();
            var trend = hours.ConvertAll(y => trends.GetValueOrDefault(ErrorGroupKeys.HourlyAppKey(x.Fingerprint, application, y)));

            // Its release is the first one only while the group's first occurrence is still among the stored errors.
            var first = own.MinBy(y => y.Timestamp);
            var firstRelease = first is not null && first.Timestamp <= x.FirstSeenAt.AddMilliseconds(1) ? first.Release : null;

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
                IsNewInLatestRelease = firstRelease is not null && string.Equals(firstRelease, latestRelease, StringComparison.Ordinal),
                LastEventId = own.Count > 0 ? own[0].Id : null,
                LastSessionId = own.Count > 0 ? own[0].SessionId : null,
            };
        });

        return (issues, total);
    }

    private async Task<Dictionary<string, long>> LoadTrendsAsync(string application, List<string> fingerprints, List<DateTime> hours, CancellationToken ct)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        var keys = fingerprints.SelectMany(x => hours.Select(y => ErrorGroupKeys.HourlyAppKey(x, application, y)));

        foreach (var chunk in keys.Chunk(KeyChunk))
        {
            var rows = await _context.Set<Statistic>()
                .AsNoTracking()
                .Where(x => chunk.Contains(x.Key))
                .Select(x => new { x.Key, x.Value })
                .ToListAsync(ct);

            foreach (var row in rows)
            {
                result[row.Key] = result.GetValueOrDefault(row.Key) + row.Value;
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<ClientVitalStatModel>> LoadVitalsAsync(string application, DateTime from, CancellationToken ct)
    {
        var rows = await Events(application)
            .Where(x => x.Type == ClientEventType.Vital)
            .Where(x => x.Timestamp >= from)
            .Where(x => x.Name != null)
            .Where(x => x.Value != null)
            .OrderByDescending(x => x.Timestamp)
            .Take(MaxVitals)
            .Select(x => new { Name = x.Name!, Value = x.Value!.Value })
            .ToListAsync(ct);

        return
        [
            .. rows
                .Where(x => ClientEventCardinality.KnownVitals.Contains(x.Name))
                .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(x =>
                    new ClientVitalStatModel
                    {
                        Name = x.Key.ToUpperInvariant(),
                        SampleCount = x.Count(),
                        AvgValue = x.Average(y => y.Value),
                        P75Value = P75(x.Select(y => y.Value)),
                    }),
        ];
    }

    private async Task<List<StoredRequest>> LoadRequestsAsync(string application, DateTime from, CancellationToken ct)
    {
        var rows = await Events(application)
            .Where(x => x.Type == ClientEventType.Request)
            .Where(x => x.Timestamp >= from)
            .OrderByDescending(x => x.Timestamp)
            .Take(MaxRequests)
            .Select(x => new { x.Name, x.Url, x.Value, x.Properties, x.TraceId, x.SessionId })
            .ToListAsync(ct);

        return rows.ConvertAll(x => new StoredRequest(
            x.Name ?? "GET",
            ErrorFingerprint.NormalizeMessage(x.Url),
            x.Value ?? 0,
            IsFailed(x.Properties),
            x.TraceId,
            x.SessionId));
    }

    private async Task<IReadOnlyList<ClientServerFailureModel>> LoadServerFailuresAsync(List<StoredRequest> requests, CancellationToken ct)
    {
        // Every traced request, the failed ones first: a job can also fail behind a request that succeeded.
        var sessionByTrace = requests
            .Where(x => x.TraceId is not null)
            .OrderByDescending(x => x.HasFailed)
            .DistinctBy(x => x.TraceId)
            .Take(MaxLookups)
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
            .Where(x => traceIds.Contains(x.TraceId))
            .Where(x => x.Outcome == AdapterCallOutcome.Failed)
            .OrderByDescending(x => x.Timestamp)
            .Take(MaxRows)
            .Select(x => new { x.Method, x.RouteTemplate, x.ExceptionType, x.Application, x.Timestamp, TraceId = x.TraceId!.Value })
            .ToListAsync(ct);

        var jobs = await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => traceIds.Contains(x.TraceId))
            .Where(x => x.Kind == JobKind.Job)
            .Where(x => x.CurrentState == State.Failed)
            .OrderByDescending(x => x.CreateTime)
            .Take(MaxRows)
            .Select(x => new { x.Id, x.Type, x.Application, x.CreateTime, TraceId = x.TraceId!.Value })
            .ToListAsync(ct);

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
            .Where(x => fingerprints.Contains(x.Fingerprint))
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
                Timestamp = x.CreateTime,
                TraceId = x.TraceId,
                JobId = x.Id,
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

    private sealed record HourCount(DateTime Hour, ClientEventType Type, bool IsCurrent, int Count);

    private sealed record SessionCount(bool IsCurrent, int Sessions, int WithErrors);

    private sealed record ReleaseRow(string Release, DateTime FirstSeenAt, DateTime LastSeenAt, int ErrorCount, int SessionCount, int SessionsWithErrors);

    private sealed record StoredRequest(string Method, string Path, double DurationMs, bool HasFailed, Guid? TraceId, string? SessionId);

    private sealed record StoredError(Guid Id, string Fingerprint, string ExceptionType, string? Message, string? Url, DateTime Timestamp, string? SessionId, string? Release);
}
