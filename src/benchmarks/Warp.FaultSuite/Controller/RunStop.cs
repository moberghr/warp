using System.Runtime.InteropServices;

namespace Warp.FaultSuite.Controller;

/// <summary>
/// Turns Ctrl+C, SIGTERM and the process exiting into a cancelled run, so a stopped run unwinds through the
/// trial's and the database's disposal (workers killed, relays closed, the container removed) instead of leaving
/// them behind. The first signal cancels and keeps the process alive until the run has ended; a second one ends it
/// at once. Only the controller registers it: a worker process stops through its own host.
/// </summary>
public sealed class RunStop : IDisposable
{
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(60);
    private readonly CancellationTokenSource _source = new();
    private readonly ManualResetEventSlim _ended = new();
    private readonly PosixSignalRegistration _terminate;
    private readonly Lock _sync = new();

    public RunStop()
    {
        Console.CancelKeyPress += OnCancelKeyPress;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminate);
    }

    public CancellationToken Token => _source.Token;

    /// <summary>What stopped the run, or null while nothing has.</summary>
    public string? Reason { get; private set; }

    /// <summary>The run has unwound: a process exit waiting on it may go on.</summary>
    public void Ended() => _ended.Set();

    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancelKeyPress;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        _terminate.Dispose();
        _ended.Set();
        _source.Dispose();
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e) => e.Cancel = Request("Ctrl+C (SIGINT)");

    private void OnTerminate(PosixSignalContext context) => context.Cancel = Request("SIGTERM");

    // Reached when something ends the process without a signal handled above (Environment.Exit, an unhandled signal):
    // the run is cancelled and given a bounded time to unwind before the runtime goes on exiting.
    private void OnProcessExit(object? sender, EventArgs e)
    {
        Request("process exit");
        _ended.Wait(ExitWait);
    }

    // True when this request cancelled the run (the signal's default action is then suppressed).
    private bool Request(string reason)
    {
        lock (_sync)
        {
            if (Reason is not null)
            {
                return false;
            }

            Reason = reason;
        }

        Console.WriteLine($"{reason}: stopping the run; its workers, relays and database are being cleaned up (again to end at once)");
        _source.Cancel();

        return true;
    }
}
