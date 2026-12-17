using Warp.Core.Enums;
using Warp.Core.Services;

namespace Warp.Core.Models;

/// <summary>
/// One frontend's health and problems (§8.27): is it healthy now, what is broken, did a release break it, how slow is it.
/// Issues and their hourly counts come from the durable error groups (§8.29); everything else from the application's
/// stored <c>ClientEventLog</c> rows, so it reaches back no further than their retention.
/// </summary>
public sealed class ClientApplicationOverviewModel
{
    public string Application { get; init; } = string.Empty;

    /// <summary>The last 24 hours.</summary>
    public ClientPeriodModel Current { get; init; } = new();

    /// <summary>The 24 hours before, or null when the events or errors read do not reach back that far: there is nothing fair to compare with.</summary>
    public ClientPeriodModel? Previous { get; init; }

    /// <summary>
    /// Events per clock hour of <see cref="Current"/>, oldest first, the hours without events included. 24 hours touch 25
    /// clock hours: the first one counts only its events within the period, so the hours add up to the period's totals.
    /// </summary>
    public IReadOnlyList<ClientHourModel> Hours { get; init; } = [];

    /// <summary>Unresolved issues with this application's errors, most recently seen first, at most 50.</summary>
    public IReadOnlyList<ClientIssueModel> Issues { get; init; } = [];

    /// <summary>All unresolved issues of this application, also those past the listed ones: the total of the issues list for it.</summary>
    public int IssueCount { get; init; }

    /// <summary>The releases of the latest events and errors, the current one first, then by last seen; at most ten.</summary>
    public IReadOnlyList<ClientReleaseModel> Releases { get; init; } = [];

    /// <summary>Core Web Vitals over the last 24 hours, among the newest 3,000 events.</summary>
    public IReadOnlyList<ClientVitalStatModel> Vitals { get; init; } = [];

    /// <summary>API requests by method and path over the last 24 hours, among the newest 3,000 events: most failures first, then slowest; at most ten.</summary>
    public IReadOnlyList<ClientRequestStatModel> Requests { get; init; } = [];

    /// <summary>
    /// Failed endpoint calls, failed jobs and jobs retrying after a failed attempt, on the traces of this frontend's requests in the last 24 hours, among the newest 3,000
    /// events: latest failure first, at most ten.
    /// </summary>
    public IReadOnlyList<ClientServerFailureModel> ServerFailures { get; init; } = [];

    /// <summary>The sessions of the latest errors, newest first, at most ten.</summary>
    public IReadOnlyList<ClientErrorSessionModel> ErrorSessions { get; init; } = [];

    /// <summary>True when more errors are stored than one read takes (10,000, or 1,000 of those stored without a fingerprint): the per-issue and per-session numbers cover the newest ones.</summary>
    public bool ErrorsAreCapped { get; init; }

    /// <summary>True when the 48 hours hold more errors than one read counts: the error counts, and a release's sessions with errors, are then lower bounds.</summary>
    public bool ErrorCountsAreCapped { get; init; }

    /// <summary>True when the last 24 hours hold more than the 3,000 events one read takes: vitals, requests and server failures cover the newest ones.</summary>
    public bool LatestEventsAreCapped { get; init; }
}

public sealed class ClientPeriodModel
{
    public int ErrorCount { get; init; }

    /// <summary>Events of every type, API requests included, as on the Applications page.</summary>
    public int EventCount { get; init; }

    /// <summary>Errors ÷ events (0 when there are none).</summary>
    public double ErrorRate { get; init; }

    /// <summary>Browser sessions (one per tab) with an event in the period.</summary>
    public int SessionCount { get; init; }

    /// <summary>Those of them with an error. Exact also when the error counts are lower bounds.</summary>
    public int SessionsWithErrors { get; init; }
}

public sealed class ClientHourModel
{
    public DateTime Hour { get; init; }

    public int Errors { get; init; }

    public int Events { get; init; }
}

/// <summary>An issue (§8.29) as one frontend sees it.</summary>
public sealed class ClientIssueModel
{
    public string Fingerprint { get; init; } = string.Empty;

    public string ExceptionType { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Culprit { get; init; } = string.Empty;

    public DateTime FirstSeenAt { get; init; }

    public DateTime LastSeenAt { get; init; }

    /// <summary>Every occurrence since the issue was first seen, in any application that has it.</summary>
    public long Count { get; init; }

    /// <summary>This application's occurrences in the hours of <see cref="Trend"/>: always its sum.</summary>
    public long RecentCount { get; init; }

    /// <summary>
    /// This application's occurrences per hour, the same hours as <see cref="ClientApplicationOverviewModel.Hours"/>. They are
    /// counted by whole hours, so the first one also holds what came before the 24 hours began: up to an hour more.
    /// </summary>
    public IReadOnlyList<long> Trend { get; init; } = [];

    public bool IsNew { get; init; }

    public bool IsRegressed { get; init; }

    /// <summary>Distinct sessions among the stored errors.</summary>
    public int SessionsAffected { get; init; }

    /// <summary>The release of the first occurrence; null when it carried none, was another application's, or is older than the recorded releases and no longer stored.</summary>
    public string? FirstRelease { get; init; }

    /// <summary>True when the issue first appeared in the current release, and another release is known to compare with.</summary>
    public bool IsNewInCurrentRelease { get; init; }

    public Guid? LastEventId { get; init; }

    public string? LastSessionId { get; init; }
}

/// <summary>One value of the script's <c>data-release</c>. Sent by the browser, so it is not a deploy (§8.23).</summary>
public sealed class ClientReleaseModel
{
    public string Release { get; init; } = string.Empty;

    /// <summary>The release most of the latest events carry.</summary>
    public bool IsCurrent { get; init; }

    public DateTime LastSeenAt { get; init; }

    /// <summary>Errors in the last 48 hours.</summary>
    public int ErrorCount { get; init; }

    /// <summary>Sessions with an error in the last 48 hours.</summary>
    public int SessionsWithErrors { get; init; }

    /// <summary>Listed issues whose first occurrence was in this release.</summary>
    public int NewIssueCount { get; init; }
}

public sealed class ClientRequestStatModel
{
    public string Method { get; init; } = string.Empty;

    /// <summary>The path with ids replaced by placeholders.</summary>
    public string Path { get; init; } = string.Empty;

    public int Count { get; init; }

    /// <summary>Requests with no response or a 5xx status. A 4xx is an answer, so it is not counted here.</summary>
    public int FailedCount { get; init; }

    public double P75Ms { get; init; }

    /// <summary>The trace of the latest failure, or null when none failed on a traced request.</summary>
    public Guid? LastFailedTraceId { get; init; }
}

/// <summary>Server work that failed on a trace a browser request started.</summary>
public sealed class ClientServerFailureModel
{
    /// <summary><see cref="ErrorSource.Endpoint"/> or <see cref="ErrorSource.Job"/>.</summary>
    public ErrorSource Source { get; init; }

    /// <summary>The route or the job type.</summary>
    public string Name { get; init; } = string.Empty;

    public string? Application { get; init; }

    /// <summary>When the call was made, or when the job last failed (when it was created, once that is no longer logged).</summary>
    public DateTime Timestamp { get; init; }

    public Guid TraceId { get; init; }

    public Guid? JobId { get; init; }

    /// <summary>True for a job whose attempt failed and that is not finished: it may still succeed, and is then no longer listed.</summary>
    public bool IsRetrying { get; init; }

    /// <summary>The server-side issue of a failed endpoint call, when there is one.</summary>
    public string? IssueFingerprint { get; init; }

    /// <summary>The browser session whose request started the trace.</summary>
    public string? SessionId { get; init; }
}

public sealed class ClientErrorSessionModel
{
    public string SessionId { get; init; } = string.Empty;

    public int ErrorCount { get; init; }

    public DateTime LastErrorAt { get; init; }

    /// <summary>The type of its latest error.</summary>
    public string LastError { get; init; } = string.Empty;

    public string? Release { get; init; }
}

/// <summary>One stored browser error of an issue, linking to its detail and its session.</summary>
public sealed class ClientIssueEventModel
{
    public Guid Id { get; init; }

    public DateTime Timestamp { get; init; }

    public string? Message { get; init; }

    public string? Url { get; init; }

    public string? Release { get; init; }

    public string? SessionId { get; init; }

    /// <summary>The trace of the last API request that failed shortly before the error: possibly related, by time only.</summary>
    public Guid? RelatedTraceId { get; init; }
}
