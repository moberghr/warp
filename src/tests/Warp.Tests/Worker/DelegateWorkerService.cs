using Warp.Worker;

namespace Warp.Tests.Worker;

// IWarpWorkerService is internal: a mock library cannot proxy it, so tests drive a worker through this.
internal sealed class DelegateWorkerService(Func<CancellationToken, Task<bool>> getAndProcessJob) : IWarpWorkerService
{
    public Task<bool> GetAndProcessJob(CancellationToken cancellationToken) => getAndProcessJob(cancellationToken);
}
