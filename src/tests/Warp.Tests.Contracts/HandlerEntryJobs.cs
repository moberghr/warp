using Warp.Core.Handlers;

namespace Warp.Tests.Contracts;

/// <summary>
/// A job and its handler in an assembly built without the source generator: no generated dispatch exists for it, so
/// the worker runs it through the reflection dispatch (JobHandlerEntryTests).
/// </summary>
public sealed class ReflectionEntryRequest : IJob;

public sealed class ReflectionEntryHandler : IJobHandler<ReflectionEntryRequest>
{
    public Task HandleAsync(ReflectionEntryRequest message, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A job the test gives a hand-registered dispatch, as an assembly built by an older generator would.</summary>
public sealed class LegacyEntryRequest : IJob;

public sealed class LegacyEntryHandler : IJobHandler<LegacyEntryRequest>
{
    public Task HandleAsync(LegacyEntryRequest message, CancellationToken cancellationToken) => Task.CompletedTask;
}
