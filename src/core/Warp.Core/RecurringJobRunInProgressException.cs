namespace Warp.Core;

/// <summary>
/// Raised by <see cref="Services.IRecurringJobService.TriggerRecurringJob"/> when a run of the recurring job
/// is still alive (its job is enqueued, scheduled or processing), and by <see cref="Services.IJobCommandService.RequeueJob"/>
/// when the job is a run of a recurring job and another run of it is alive: one run of a recurring job is alive at a
/// time, so nothing is created or requeued. The dashboard answers it with 409.
/// </summary>
public sealed class RecurringJobRunInProgressException : Exception
{
    public RecurringJobRunInProgressException()
        : base("A run of this recurring job is still in progress.")
    {
    }

    public RecurringJobRunInProgressException(string message)
        : base(message)
    {
    }

    public RecurringJobRunInProgressException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
