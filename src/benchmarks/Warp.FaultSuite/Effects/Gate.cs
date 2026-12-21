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

    /// <summary>Releases every pinned attempt, on every process.</summary>
    public void Open() => File.WriteAllText(_path, "open");

    /// <summary>Releases the pinned attempts of one process only.</summary>
    public void OpenFor(int pid) => File.WriteAllText(PathFor(pid), "open");

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        // The wait is the pinned handler's work, the part a long-running job's body plays.
        var own = PathFor(Environment.ProcessId);
        while (!File.Exists(_path) && !File.Exists(own))
        {
            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    private string PathFor(int pid) => $"{_path}.{pid.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}
