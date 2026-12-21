namespace Warp.FaultSuite.Effects;

/// <summary>
/// The cross-process barrier: pinned handlers wait until the controller creates the gate file. It plays the part
/// of <c>BarrierSignal.CanFinish</c> across processes, so the controller knows exactly which attempts are running
/// when it injects a fault.
/// </summary>
public sealed class Gate
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    private readonly string _path;

    public Gate(string path) => _path = path;

    public void Open() => File.WriteAllText(_path, "open");

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        // The wait is the pinned handler's work, the part a long-running job's body plays.
        while (!File.Exists(_path))
        {
            await Task.Delay(PollInterval, cancellationToken);
        }
    }
}
