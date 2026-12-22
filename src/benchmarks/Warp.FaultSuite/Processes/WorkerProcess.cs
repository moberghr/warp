using System.Diagnostics;
using System.Globalization;

namespace Warp.FaultSuite.Processes;

/// <summary>
/// One worker process: started from this program's own binary in the worker role, its output written to a log
/// file, and ended by SIGKILL (a fault) or SIGTERM (a clean stop). Unix only: the suite runs on Linux and macOS.
/// <para>
/// The worker is started through a shell that runs it in the background and waits for it, so the worker is this
/// program's grandchild, not its child. A child that is stopped (SIGSTOP) raises SIGCHLD in its parent, and on
/// macOS the runtime's child reaping then loops on the stopped child and never reaps any other, so the controller
/// hung at its next signal. The shell takes that SIGCHLD instead and keeps waiting; it exits, with the worker's
/// status, when the worker exits. Every signal goes to the worker's own pid, which the shell prints first.
/// </para>
/// </summary>
public sealed class WorkerProcess : IDisposable
{
    private readonly Process _process;
    private readonly Task _pump;

    private WorkerProcess(WorkerOptions options, Process process, Task pump, int pid)
    {
        Options = options;
        _process = process;
        _pump = pump;
        Pid = pid;
    }

    public WorkerOptions Options { get; }

    /// <summary>The worker's own process id (not the shell's): the one its handlers record.</summary>
    public int Pid { get; }

    public bool HasExited => _process.HasExited;

    /// <summary>When the process ended (UTC); only valid once <see cref="HasExited"/>.</summary>
    public DateTime ExitedAt => _process.ExitTime.ToUniversalTime();

    /// <summary>The process's exit code; only valid once <see cref="HasExited"/>.</summary>
    public int ExitCode => _process.ExitCode;

    public static WorkerProcess Start(WorkerOptions options, string logPath)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("No process path to start a worker from.");
        var info = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("\"$0\" \"$@\" & echo $!; wait $!");
        info.ArgumentList.Add(path);

        // Run as `dotnet app.dll`, the process path is the dotnet host, which needs the assembly back.
        if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            info.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        }

        foreach (var argument in options.ToArguments())
        {
            info.ArgumentList.Add(argument);
        }

        var process = Process.Start(info) ?? throw new InvalidOperationException($"Worker {options.Name} did not start.");
        var first = process.StandardOutput.ReadLine();
        if (!int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
        {
            throw new InvalidOperationException($"Worker {options.Name}: the shell printed no pid (got '{first}').");
        }

        var pump = PumpAsync(process, logPath);

        return new WorkerProcess(options, process, pump, pid);
    }

    /// <summary>SIGKILL, then waits until the process is gone. Returns the moment it was confirmed gone.</summary>
    public async Task<DateTime> KillAsync()
    {
        await SignalAsync("-KILL");
        await _process.WaitForExitAsync();

        return DateTime.UtcNow;
    }

    /// <summary>SIGTERM (the host's graceful stop); kills it if it is still running at the deadline. True when it stopped by itself.</summary>
    public async Task<bool> StopAsync(TimeSpan deadline)
    {
        if (_process.HasExited)
        {
            return true;
        }

        await SignalAsync("-TERM");

        using var timeout = new CancellationTokenSource(deadline);
        try
        {
            await _process.WaitForExitAsync(timeout.Token);

            return true;
        }
        catch (OperationCanceledException)
        {
            await KillAsync();

            return false;
        }
    }

    /// <summary>SIGSTOP: the process stops where it is, its sockets open, until <see cref="ResumeAsync"/>.</summary>
    public Task PauseAsync() => SignalAsync("-STOP");

    /// <summary>SIGCONT.</summary>
    public Task ResumeAsync() => SignalAsync("-CONT");

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                using var kill = Process.Start("kill", ["-KILL", Pid.ToString(CultureInfo.InvariantCulture)]);
                kill.WaitForExit();
                _process.Kill();
                _process.WaitForExit();
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }

        _pump.Wait(TimeSpan.FromSeconds(5));
        _process.Dispose();
    }

    private async Task SignalAsync(string signal)
    {
        using var kill = Process.Start("kill", [signal, Pid.ToString(CultureInfo.InvariantCulture)]);
        await kill.WaitForExitAsync();
    }

    private static async Task PumpAsync(Process process, string logPath)
    {
        await using var log = new StreamWriter(logPath) { AutoFlush = true };
        var gate = new SemaphoreSlim(1);

        async Task CopyAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                await gate.WaitAsync();
                try
                {
                    await log.WriteLineAsync(line);
                }
                finally
                {
                    gate.Release();
                }
            }
        }

        await Task.WhenAll(CopyAsync(process.StandardOutput), CopyAsync(process.StandardError));
    }
}
