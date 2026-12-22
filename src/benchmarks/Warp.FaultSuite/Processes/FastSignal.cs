using System.Runtime.InteropServices;

namespace Warp.FaultSuite.Processes;

/// <summary>
/// SIGKILL straight through libc, for a kill aimed at a moment that lasts milliseconds: starting a <c>kill</c>
/// process first, as <see cref="WorkerProcess"/> does, costs tens of them. The process is then killed again and
/// waited for through <see cref="WorkerProcess.KillAsync"/>, which records the death; a second SIGKILL to a process
/// already dying does nothing.
/// </summary>
internal static class FastSignal
{
    private const int SigKill = 9;

    public static void Kill(int pid) => _ = SendSignal(pid, SigKill);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendSignal(int pid, int signal);
}
