using System.Collections.Concurrent;
using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

/// <summary>Pins the handlers of <see cref="TakenOverRequest"/> and reports which of them saw their token cancelled.</summary>
public class TakenOverSignal
{
    public SemaphoreSlim Running { get; } = new(0);

    public SemaphoreSlim CanFinish { get; } = new(0);

    public SemaphoreSlim Cancelled { get; } = new(0);

    public ConcurrentQueue<string> CancelledLabels { get; } = new();

    // Run by the handler as it reports its cancellation, before it returns or throws: what the worker does from
    // here on comes after it.
    public Action? OnCancelled { get; set; }

    public void ReportCancelled(string label)
    {
        OnCancelled?.Invoke();
        CancelledLabels.Enqueue(label);
        Cancelled.Release();
    }
}

public class TakenOverRequest : IJob
{
    public string Label { get; set; } = string.Empty;

    // False: the handler never looks at its token and returns once released, whatever happened to its job.
    public bool ObservesToken { get; set; } = true;

    // True: once its token is cancelled the handler reports it, then waits on the barrier before it throws, holding the
    // window between the monitor's cancel and the worker's arm.
    public bool PinnedAfterCancel { get; set; }
}

/// <summary>Parks on the barrier until released or until its token is cancelled, which it reports.</summary>
public class TakenOverCommand : IJobHandler<TakenOverRequest>
{
    private readonly TakenOverSignal _signal;

    public TakenOverCommand(TakenOverSignal signal) => _signal = signal;

    public async Task HandleAsync(TakenOverRequest message, CancellationToken cancellationToken)
    {
        _signal.Running.Release();
        if (!message.ObservesToken)
        {
            await using var registration = cancellationToken.Register(() => _signal.ReportCancelled(message.Label));
            await _signal.CanFinish.WaitAsync(CancellationToken.None);

            return;
        }

        try
        {
            await _signal.CanFinish.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _signal.ReportCancelled(message.Label);
            if (message.PinnedAfterCancel)
            {
                await _signal.CanFinish.WaitAsync(CancellationToken.None);
            }

            throw;
        }
    }
}
