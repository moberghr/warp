using Microsoft.Extensions.DependencyInjection;
using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

/// <summary>A job whose behaviour opens a scope before the handler, as a policy store's first read does.</summary>
public class ScopeBeforeHandlerRequest : IJob;

public class ScopeBeforeHandlerCommand : IJobHandler<ScopeBeforeHandlerRequest>
{
    public Task HandleAsync(ScopeBeforeHandlerRequest message, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Holds on a <see cref="BarrierSignal"/> before the handler, then opens a scope: once the host has disposed its
/// services that throws <see cref="ObjectDisposedException"/>, before the handler is entered.
/// </summary>
public sealed class ScopeBeforeHandlerBehaviour : IPipelineBehavior<ScopeBeforeHandlerRequest, Unit>
{
    private readonly BarrierSignal _signal;
    private readonly IServiceScopeFactory _scopes;

    public ScopeBeforeHandlerBehaviour(BarrierSignal signal, IServiceScopeFactory scopes)
    {
        _signal = signal;
        _scopes = scopes;
    }

    public async Task<Unit> HandleAsync(ScopeBeforeHandlerRequest request, RequestHandlerDelegate<ScopeBeforeHandlerRequest, Unit> next, CancellationToken cancellationToken)
    {
        _signal.Running.Release();
        await _signal.CanFinish.WaitAsync(cancellationToken);

        // Opened once, open for good: a job that wrongly runs again must fail its test, not park the host's stop.
        _signal.CanFinish.Release();

        using (_scopes.CreateScope())
        {
            return await next(request, cancellationToken);
        }
    }
}

/// <summary>A job whose handler is still being built by the worker, before the dispatch began, when the host goes.</summary>
public class BuiltAfterStopRequest : IJob;

/// <summary>
/// Holds in its constructor (the worker finding the handler by type) on a <see cref="BarrierSignal"/>, then opens a
/// scope: once the host has disposed its services that throws <see cref="ObjectDisposedException"/>, before the
/// dispatch has begun.
/// </summary>
public class BuiltAfterStopCommand : IJobHandler<BuiltAfterStopRequest>
{
    public BuiltAfterStopCommand(BarrierSignal signal, IServiceScopeFactory scopes)
    {
        signal.Running.Release();
        signal.CanFinish.Wait();

        // Opened once, open for good: a later build must not park the host's stop.
        signal.CanFinish.Release();

        scopes.CreateScope().Dispose();
    }

    public Task HandleAsync(BuiltAfterStopRequest message, CancellationToken cancellationToken) => Task.CompletedTask;
}
