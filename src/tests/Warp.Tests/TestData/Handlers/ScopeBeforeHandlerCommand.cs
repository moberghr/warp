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
