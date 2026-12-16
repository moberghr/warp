using Microsoft.Extensions.Time.Testing;

namespace Warp.Tests.Helpers;

// Signals when a loop first reads the clock's timestamp and when it starts waiting on the clock, so a test advances
// the clock only once the timer exists.
internal sealed class SignallingTimeProvider : FakeTimeProvider
{
    public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource TimestampRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override long GetTimestamp()
    {
        var timestamp = base.GetTimestamp();
        TimestampRead.TrySetResult();

        return timestamp;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        TimerCreated.TrySetResult();

        return timer;
    }
}
