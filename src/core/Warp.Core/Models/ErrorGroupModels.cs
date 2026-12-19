using Warp.Core.Enums;

namespace Warp.Core.Models;

/// <summary>
/// Read-side shapes for the error grouping / Issues dashboard (§8.29). The summary is the list-row projection of
/// an <c>ErrorGroup</c>; the detail adds the representative sample and the durable hourly trend
/// (<c>errorgroup:</c> Counter fold, survives raw-row cleanup, §8.22).
/// </summary>
public sealed class ErrorGroupSummaryModel
{
    public string Fingerprint { get; init; } = string.Empty;

    public ErrorSource Source { get; init; }

    public ErrorKind Kind { get; init; }

    public string ExceptionType { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Culprit { get; init; } = string.Empty;

    public int? StatusCode { get; init; }

    public string? Application { get; init; }

    public DateTime FirstSeenAt { get; init; }

    public DateTime LastSeenAt { get; init; }

    public long Count { get; init; }

    public ErrorGroupStatus Status { get; init; }

    /// <summary>First seen within the last 24h — flags a freshly-appeared issue.</summary>
    public bool IsNew { get; init; }

    /// <summary>An unresolved group that was previously resolved/ignored (its status changed) — a regression.</summary>
    public bool IsRegressed { get; init; }
}

public sealed class ErrorGroupTrendPoint
{
    public DateTime Hour { get; init; }

    public long Count { get; init; }
}

/// <summary>
/// One recent occurrence in a group's rolling window (§8.29) — parsed from the group's <c>RecentSamples</c> JSON.
/// Newest-first, capped at 10. Only populated when <c>CaptureErrorSamples</c> is on.
/// </summary>
public sealed class ErrorSampleModel
{
    public Guid? TraceId { get; init; }

    public DateTime Timestamp { get; init; }

    public string? Message { get; init; }

    public string? Version { get; init; }

    /// <summary>The job whose attempt threw, for a job issue; null for other sources and for a sample stored before 10.1.</summary>
    public Guid? JobId { get; init; }
}

public sealed class ErrorGroupDetailModel
{
    public string Fingerprint { get; init; } = string.Empty;

    public ErrorSource Source { get; init; }

    public ErrorKind Kind { get; init; }

    public string ExceptionType { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Culprit { get; init; } = string.Empty;

    public int? StatusCode { get; init; }

    public string? Application { get; init; }

    public DateTime FirstSeenAt { get; init; }

    public DateTime LastSeenAt { get; init; }

    public long Count { get; init; }

    public ErrorGroupStatus Status { get; init; }

    public bool IsNew { get; init; }

    public bool IsRegressed { get; init; }

    /// <summary>A raw, truncated representative (message + top frames). Null when <c>CaptureErrorSamples</c> is off.</summary>
    public string? LastSample { get; init; }

    /// <summary>Trace id of the most recent occurrence, for the "jump to trace" link. Null when unavailable.</summary>
    public Guid? SampleTraceId { get; init; }

    /// <summary>App version at first sight of this issue (§8.23), for a browser error the frontend's release — the "introduced in" hint. Null when unreported.</summary>
    public string? FirstSeenVersion { get; init; }

    /// <summary>App version of the most recent occurrence — a bump vs <see cref="FirstSeenVersion"/> flags a still-live issue across a deploy.</summary>
    public string? LastSeenVersion { get; init; }

    /// <summary>When the issue was first seen in each release, newest first, at most 50. For an issue older than this record it starts at the upgrade, not at the issue's first occurrence.</summary>
    public IReadOnlyList<ErrorGroupReleaseModel> Releases { get; init; } = [];

    /// <summary>Deployment environment observed at first sight (§8.23). Null when unreported.</summary>
    public string? Environment { get; init; }

    /// <summary>The most-recent occurrences (newest first, capped 10) parsed from <c>RecentSamples</c>. Empty when unavailable.</summary>
    public IReadOnlyList<ErrorSampleModel> RecentSamples { get; init; } = [];

    /// <summary>The last 24 hourly buckets, ascending — folded from the durable <c>errorgroup:</c> trend keys.</summary>
    public IReadOnlyList<ErrorGroupTrendPoint> Trend { get; init; } = [];
}

public sealed class ErrorGroupListModel
{
    public IReadOnlyList<ErrorGroupSummaryModel> Items { get; init; } = [];

    public int Total { get; init; }
}

public sealed class ErrorGroupReleaseModel
{
    /// <summary>The application that release is of; null when the occurrence had none.</summary>
    public string? Application { get; init; }

    public string Release { get; init; } = string.Empty;

    public DateTime FirstSeenAt { get; init; }
}
