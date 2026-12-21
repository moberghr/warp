using Microsoft.EntityFrameworkCore.ChangeTracking;
using Warp.Core.Entities;
using Warp.Core.Enums;

namespace Warp.Worker;

// What a single-worker finalization changes on the claimed job besides the columns every ending sets, taken before
// the first try of the write: a retried write stages its ending again from the job as the attempt left it, not from
// what a failed try made of it (a pending cancel applied, the mode the row was expected to carry).
internal readonly record struct AttemptEnding(State State, DateTime ScheduleTime, string? HandlerType, string? Metadata, CancellationMode ExpectedMode)
{
    public static AttemptEnding Of(Job job, CancellationMode expectedMode) =>
        new(job.CurrentState, job.ScheduleTime, job.HandlerType, job.Metadata, expectedMode);

    public void Restore(Job job, PropertyEntry<Job, CancellationMode> mode)
    {
        job.CurrentState = State;
        job.ScheduleTime = ScheduleTime;
        job.HandlerType = HandlerType;
        job.Metadata = Metadata;
        mode.OriginalValue = ExpectedMode;
    }
}
