using System.Runtime.InteropServices;

namespace Warp.Worker.Services;

[StructLayout(LayoutKind.Auto)]
internal readonly record struct StaleJobRecoveryResult(int Requeued, int Failed, int Deleted, int LimitReached = 0)
{
    public int Total => Requeued + Failed + Deleted;
}
