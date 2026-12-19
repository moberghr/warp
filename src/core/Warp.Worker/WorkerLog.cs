using Microsoft.Extensions.Logging;

namespace Warp.Worker;

// The worker's per-job log lines, source-generated: each checks IsEnabled itself and, when the level is
// on, logs without the params array and the boxed ids a LogInformation call allocates for every job.
internal static partial class WorkerLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {workerId} fetched job {id}")]
    public static partial void FetchedJob(ILogger logger, Guid workerId, Guid id);

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {workerId} executing job {id}")]
    public static partial void ExecutingJob(ILogger logger, Guid workerId, Guid id);

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {workerId} completed job {id}")]
    public static partial void CompletedJob(ILogger logger, Guid workerId, Guid id);

    // One failed attempt, retried or not, in both worker modes. Warning: the job's state and its log row record the
    // failure, and the stored log row carries the trimmed stack (rule 6.26), so the stack is not repeated here: at
    // Error with the exception, a busy retrying queue wrote many MB of stack traces for nothing.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Error executing job {id}: {exceptionType}: {message}")]
    public static partial void AttemptFailed(ILogger logger, Guid id, string exceptionType, string message);
}
