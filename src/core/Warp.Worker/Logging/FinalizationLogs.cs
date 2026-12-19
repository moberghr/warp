using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Handlers;
using Warp.Core.Services;

namespace Warp.Worker.Logging;

/// <summary>
/// Builds the <see cref="JobLog"/> row(s) that record a job's transition to its final state
/// after worker execution. Shared between <c>WarpWorkerService</c> (individual-worker mode)
/// and <c>WarpDispatcherWorker</c> (dispatcher mode) so the two execution paths never drift
/// on the event-type vocabulary, message formatting, or split-on-retry behavior.
/// </summary>
internal static class FinalizationLogs
{
    // A failure row keeps at most this much of the exception's message and of its (trimmed, §6.26) text, the
    // inner exceptions' included: enough for any real trace, and a handler that puts a large value in an
    // exception message does not write it to every attempt's row.
    internal const int MaxMessageLength = 4096;
    internal const int MaxExceptionLength = 16_384;

    /// <summary>
    /// Returns one or two log rows describing the job's transition. A retry-due-to-error
    /// (terminal state is <see cref="State.Enqueued"/> or <see cref="State.Scheduled"/> AND
    /// <paramref name="error"/> is non-null) emits a <c>Failed</c> row carrying the exception
    /// followed by a <c>Scheduled</c>/<c>Enqueued</c> row carrying the next-attempt timestamp.
    /// All other transitions emit a single row whose <c>EventType</c> matches the literal state.
    /// </summary>
    public static IReadOnlyList<JobLog> Build(
        Job job,
        Exception? error,
        double? durationMs,
        Guid workerId,
        DateTime now,
        JobOutcome? outcome)
    {
        var state = job.CurrentState;

        if (error != null && (state == State.Enqueued || state == State.Scheduled))
        {
            var scheduledAt = job.ScheduleTime.ToString("o", CultureInfo.InvariantCulture);
            return
            [
                new JobLog
                {
                    JobId = job.Id,
                    EventType = JobLogEventTypes.Failed,
                    Timestamp = now,
                    Level = "Error",
                    Message = Cap(outcome?.LogMessage ?? error.Message, MaxMessageLength),
                    Exception = Cap(HandlerStackTrace.Trim(error.ToString()), MaxExceptionLength),
                    DurationMs = durationMs,
                    WorkerId = workerId,
                },
                new JobLog
                {
                    JobId = job.Id,
                    EventType = state == State.Scheduled ? JobLogEventTypes.Scheduled : JobLogEventTypes.Enqueued,
                    Timestamp = now,
                    Level = "Information",
                    Message = $"Retry scheduled for {scheduledAt}",
                    WorkerId = workerId,
                },
            ];
        }

        var eventType = state switch
        {
            State.Completed => JobLogEventTypes.Completed,
            State.Failed => JobLogEventTypes.Failed,
            State.Enqueued => JobLogEventTypes.Enqueued,
            State.Scheduled => JobLogEventTypes.Scheduled,
            State.Deleted => JobLogEventTypes.Deleted,
            _ => state.ToString(),
        };

        var logMessage = outcome?.LogMessage
            ?? (error != null ? error.Message : $"Job {job.Id} {eventType.ToLowerInvariant()}");

        return
        [
            new JobLog
            {
                JobId = job.Id,
                EventType = eventType,
                Timestamp = now,
                Level = state == State.Failed ? "Error" : "Information",
                Message = Cap(logMessage, MaxMessageLength),
                Exception = Cap(HandlerStackTrace.Trim(error?.ToString()), MaxExceptionLength),
                DurationMs = durationMs,
                WorkerId = workerId,
            },
        ];
    }

    // Keeps the start (the type, the message, the top frames), never splits a surrogate pair, and ends a cut value
    // with a marker so a reader knows the text continued.
    [return: NotNullIfNotNull(nameof(value))]
    private static string? Cap(string? value, int max)
    {
        if (value is null || value.Length <= max)
        {
            return value;
        }

        var cut = max - 1;
        if (char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return string.Concat(value.AsSpan(0, cut), "…");
    }
}
