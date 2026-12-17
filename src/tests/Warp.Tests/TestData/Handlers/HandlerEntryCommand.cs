using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

/// <summary>A public job, so the generator writes its typed dispatch; the handler does nothing.</summary>
public class HandlerEntryRequest : IJob;

public class HandlerEntryCommand : IJobHandler<HandlerEntryRequest>
{
    public Task HandleAsync(HandlerEntryRequest message, CancellationToken cancellationToken) => Task.CompletedTask;
}
