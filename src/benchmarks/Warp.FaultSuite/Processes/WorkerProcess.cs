using System.Diagnostics;
using System.Globalization;

namespace Warp.FaultSuite.Processes;

/// <summary>
/// One worker process: started from this program's own binary in the worker role, its output written to a log
/// file, and ended by SIGKILL (a fault) or SIGTERM (a clean stop). Unix only: the suite runs on Linux and macOS.
/// </summary>
public sealed class WorkerProcess : IDisposable
{
    private readonly Process _process;
    private readonly Task _pump;

    private WorkerProcess(WorkerOptions options, Process process, Task pump)
    {
        Options = options;
        _process = process;
        _pump = pump;
        Pid = process.Id;
    }

    public WorkerOptions Options { get; }

    public int Pid { get; }

    public bool HasExited => _process.HasExited;

    public static WorkerProcess Start(WorkerOptions options, string logPath)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("No process path to start a worker from.");
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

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
        var pump = PumpAsync(process, logPath);

        return new WorkerProcess(options, process, pump);
    }

    /// <summary>SIGKILL, then waits until the process is gone. Returns the moment it was confirmed gone.</summary>
    public async Task<DateTime> KillAsync()
    {
        _process.Kill();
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

        using (var signal = Process.Start("kill", ["-TERM", Pid.ToString(CultureInfo.InvariantCulture)]))
        {
            await signal.WaitForExitAsync();
        }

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

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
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
