using Warp.Core.Handlers;
using Warp.Core.RunAgain;

namespace Warp.Tests.TestData.Handlers;

// The delay is the smallest a handler may ask for: the row goes to Scheduled and the test server's activation
// (every 250 ms) brings it back.
internal static class RunAgainDelays
{
    public static readonly TimeSpan Shortest = TimeSpan.FromMilliseconds(1);
}

/// <summary>Runs again until it has been run again <see cref="Times"/> times, then completes.</summary>
public class RunAgainUntilRequest : IJob
{
    public int Times { get; set; }
}

public class RunAgainUntilCommand : IJobHandler<RunAgainUntilRequest>
{
    private readonly IJobContext _jobContext;

    public RunAgainUntilCommand(IJobContext jobContext)
    {
        _jobContext = jobContext;
    }

    public Task HandleAsync(RunAgainUntilRequest message, CancellationToken cancellationToken)
    {
        if (_jobContext.RunAgainCount() < message.Times)
        {
            _jobContext.RunAgainIn(RunAgainDelays.Shortest);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Always asks to run again; its limit ends it.</summary>
[RunAgainLimit(2)]
public class RunAgainForeverRequest : IJob;

public class RunAgainForeverCommand : IJobHandler<RunAgainForeverRequest>
{
    private readonly IJobContext _jobContext;

    public RunAgainForeverCommand(IJobContext jobContext)
    {
        _jobContext = jobContext;
    }

    public Task HandleAsync(RunAgainForeverRequest message, CancellationToken cancellationToken)
    {
        _jobContext.RunAgainIn(RunAgainDelays.Shortest);

        return Task.CompletedTask;
    }
}

/// <summary>First run asks to run again and then throws (retried); the retry asks to run again; the last run completes.</summary>
public class ThrowThenRunAgainRequest : IJob;

public class ThrowThenRunAgainCommand : IJobHandler<ThrowThenRunAgainRequest>
{
    private readonly IJobContext _jobContext;

    public ThrowThenRunAgainCommand(IJobContext jobContext)
    {
        _jobContext = jobContext;
    }

    public Task HandleAsync(ThrowThenRunAgainRequest message, CancellationToken cancellationToken)
    {
        if (_jobContext.RunAgainCount() > 0)
        {
            return Task.CompletedTask;
        }

        _jobContext.RunAgainIn(RunAgainDelays.Shortest);
        if (!_jobContext.Metadata.ContainsKey("RetriedTimes"))
        {
            throw new InvalidOperationException("Failed after asking to run again");
        }

        return Task.CompletedTask;
    }
}

/// <summary>A routed message whose handler runs again once.</summary>
public class RunAgainOnceMessage : IMessage;

public class RunAgainOnceMessageHandler : IMessageHandler<RunAgainOnceMessage>
{
    private readonly IJobContext _jobContext;

    public RunAgainOnceMessageHandler(IJobContext jobContext)
    {
        _jobContext = jobContext;
    }

    public Task HandleAsync(RunAgainOnceMessage message, CancellationToken cancellationToken)
    {
        if (_jobContext.RunAgainCount() == 0)
        {
            _jobContext.RunAgainIn(RunAgainDelays.Shortest);
        }

        return Task.CompletedTask;
    }
}
