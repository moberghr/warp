using Warp.Core.BackgroundServices;
using Warp.FaultSuite.Effects;

namespace Warp.FaultSuite.Jobs;

/// <summary>
/// A cluster singleton that records each of its runs: a row when it starts, a beat every
/// <see cref="BeatInterval"/> while it runs, an end when its token is cancelled (its lease lost, or the host
/// stopping). Two processes beating at once are two holders.
/// </summary>
public sealed class SingletonProbeService(SingletonRuns runs) : WarpBackgroundService
{
    public static readonly TimeSpan BeatInterval = TimeSpan.FromMilliseconds(200);

    public override ServiceScope Scope => ServiceScope.Singleton;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var runId = Guid.NewGuid();
        await runs.StartedAsync(runId);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await runs.BeatAsync(runId);
                await Task.Delay(BeatInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Lease lost or host stopping: the run ends here.
        }

        await runs.EndedAsync(runId);
    }
}
