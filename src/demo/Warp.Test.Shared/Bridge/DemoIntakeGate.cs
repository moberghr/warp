using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Warp.Core;
using Warp.Core.Handlers;

namespace Warp.Test.Shared.Bridge;

// Demo-only: holds back the fulfilment listener's receives for a while, so a walkthrough can show what a stopped
// consumer looks like (messages piling up at the broker, then a spike in the time they waited). This is not a Warp
// feature and Warp is unaware of it: the listener keeps running and long-polling, the SQS client in warp-worker just
// answers "no messages" for the orders queue until the gate opens. Closed by the PauseFulfilmentIntake job, which
// /seed/bridge/pause-fulfilment enqueues, so it reaches the process that runs the listener.
public sealed class DemoIntakeGate
{
    private long _closedUntilUtcTicks;

    public void CloseFor(TimeSpan duration, TimeProvider time) =>
        Interlocked.Exchange(ref _closedUntilUtcTicks, (time.GetUtcNow() + duration).UtcTicks);

    public TimeSpan Remaining(TimeProvider time)
    {
        var remaining = Interlocked.Read(ref _closedUntilUtcTicks) - time.GetUtcNow().UtcTicks;

        return remaining > 0 ? TimeSpan.FromTicks(remaining) : TimeSpan.Zero;
    }
}

// The demo's SQS client: the real one, except receives from the orders queue while the gate is closed.
public sealed class DemoGatedSqsClient : AmazonSQSClient
{
    private readonly DemoIntakeGate _gate;
    private readonly TimeProvider _time;

    public DemoGatedSqsClient(AWSCredentials credentials, AmazonSQSConfig config, DemoIntakeGate gate, TimeProvider time)
        : base(credentials, config)
    {
        _gate = gate;
        _time = time;
    }

    public override async Task<ReceiveMessageResponse> ReceiveMessageAsync(ReceiveMessageRequest request, CancellationToken cancellationToken = default)
    {
        var remaining = _gate.Remaining(_time);
        if (remaining > TimeSpan.Zero && request.QueueUrl.EndsWith("/" + DemoBridge.OrdersQueue, StringComparison.Ordinal))
        {
            // What an empty long poll looks like, cut short when the gate opens.
            var wait = TimeSpan.FromSeconds(Math.Clamp(request.WaitTimeSeconds ?? 0, 1, 20));
            await Task.Delay(remaining < wait ? remaining : wait, _time, cancellationToken);

            return new ReceiveMessageResponse { Messages = [] };
        }

        return await base.ReceiveMessageAsync(request, cancellationToken);
    }
}

/// <summary>Closes the <see cref="DemoIntakeGate"/> of the process that runs it (warp-worker) for <see cref="Seconds"/>.</summary>
public class PauseFulfilmentIntake : IJob
{
    public int Seconds { get; set; }
}

public class PauseFulfilmentIntakeHandler : IJobHandler<PauseFulfilmentIntake>
{
    private readonly DemoIntakeGate _gate;
    private readonly TimeProvider _time;

    public PauseFulfilmentIntakeHandler(DemoIntakeGate gate, TimeProvider time)
    {
        _gate = gate;
        _time = time;
    }

    public Task HandleAsync(PauseFulfilmentIntake message, CancellationToken cancellationToken)
    {
        _gate.CloseFor(TimeSpan.FromSeconds(Math.Clamp(message.Seconds, 1, 600)), _time);

        return Task.CompletedTask;
    }
}
