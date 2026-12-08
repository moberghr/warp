using Warp.Core.Enums;

namespace Warp.Core.ErrorGrouping;

/// <summary>
/// Records an error that no job, endpoint call, outbound call or client event carries, so it is grouped into an
/// issue like the others (§8.29): a bridge message that could not be mapped, for example. Appends one
/// <c>ErrorOccurrence</c> inbox row; <c>ErrorGroupAggregator</c> fingerprints and groups it off this path.
/// Registered by <c>AddWarp</c>. Does nothing while error grouping is off (<c>ErrorGroupingInterval = null</c>).
/// </summary>
internal interface IErrorOccurrenceRecorder
{
    /// <summary>
    /// Saves one occurrence in its own transaction. Best effort: a failed write is logged at Warning and not
    /// thrown, so a caller's own work never fails because its error could not be recorded. Only cancellation of
    /// <paramref name="ct"/> and an invalid report throw.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The source is one Warp's own pipelines record (<see cref="ErrorSource.Job"/>, <see cref="ErrorSource.Endpoint"/>,
    /// <see cref="ErrorSource.Adapter"/>, <see cref="ErrorSource.Client"/>): only <see cref="ErrorSource.Bridge"/> is
    /// accepted. Or the error type is empty.
    /// </exception>
    Task RecordAsync(ErrorOccurrenceReport report, CancellationToken ct);
}

/// <summary>
/// One error to record. Identity is (<see cref="Source"/>, <see cref="ErrorType"/>, the top in-app frame of
/// <see cref="Stack"/> or else <see cref="Culprit"/>); <see cref="Message"/> becomes the PII-safe title once
/// normalized. Never put payloads, bodies or personal data in any field (§1.2).
/// </summary>
internal sealed class ErrorOccurrenceReport
{
    /// <summary>Where the error came from: <see cref="ErrorSource.Bridge"/>, the only source not recorded by Warp's own pipelines.</summary>
    public required ErrorSource Source { get; init; }

    /// <summary>The error's kind: an exception type name, or a stable label such as <c>UnmappableMessage</c>.</summary>
    public required string ErrorType { get; init; }

    /// <summary>What the error is about, shown on the issue (a queue, a listener); the grouping locus without a stack.</summary>
    public required string Culprit { get; init; }

    /// <summary>A short, body-free description; its variable parts are normalized out of the issue title.</summary>
    public string? Message { get; init; }

    /// <summary>Stack frames, when the error is an exception; the top in-app frame refines the grouping.</summary>
    public string? Stack { get; init; }

    /// <summary>The trace the error belongs to, when there is one.</summary>
    public Guid? TraceId { get; init; }
}
