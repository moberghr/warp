using System.Runtime.CompilerServices;
using Warp.Core.Handlers;

namespace Warp.Mediator.Tests;

public sealed class CallLog
{
    public List<string> Entries { get; } = [];
}

public sealed class ScopeState
{
    public Guid Id { get; } = Guid.NewGuid();

    public string Tenant { get; set; } = "none";
}

public sealed record Greet(string Name) : IRequest<string>;

public sealed class GreetHandler : IRequestHandler<Greet, string>
{
    public Task<string> HandleAsync(Greet request, CancellationToken cancellationToken) =>
        Task.FromResult($"Hello {request.Name}");
}

public sealed class GreetBehavior(CallLog log) : IPipelineBehavior<Greet, string>
{
    public async Task<string> HandleAsync(Greet request, RequestHandlerDelegate<Greet, string> next, CancellationToken cancellationToken)
    {
        log.Entries.Add("before Greet");
        var response = await next(request, cancellationToken);
        log.Entries.Add("after Greet");

        return response;
    }
}

public sealed record CountTo(int Last) : IStreamRequest<int>;

public sealed class CountToHandler : IStreamRequestHandler<CountTo, int>
{
    public async IAsyncEnumerable<int> HandleAsync(CountTo request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var i = 1; i <= request.Last; i++)
        {
            await Task.Yield();

            yield return i;
        }
    }
}

public sealed class TimesTen : IStreamPipelineBehavior<CountTo, int>
{
    public async IAsyncEnumerable<int> HandleAsync(CountTo request, StreamHandlerDelegate<CountTo, int> next, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in next(request, cancellationToken))
        {
            yield return item * 10;
        }
    }
}

public sealed class WhichScope : IRequest<Guid>;

public sealed class WhichScopeHandler(ScopeState state) : IRequestHandler<WhichScope, Guid>
{
    public Task<Guid> HandleAsync(WhichScope request, CancellationToken cancellationToken) => Task.FromResult(state.Id);
}

public sealed class WhichTenant : IRequest<string>;

public sealed class WhichTenantHandler(ScopeState state) : IRequestHandler<WhichTenant, string>
{
    public Task<string> HandleAsync(WhichTenant request, CancellationToken cancellationToken) => Task.FromResult(state.Tenant);
}

public sealed class CopyTenant : ISendScopeInitializer
{
    public void Initialize(IServiceProvider parent, IServiceProvider child)
    {
        var from = (ScopeState)parent.GetService(typeof(ScopeState))!;
        var to = (ScopeState)child.GetService(typeof(ScopeState))!;
        to.Tenant = from.Tenant;
    }
}

// Nothing handles these two.
public sealed record Unhandled : IRequest<string>;

public sealed record UnhandledStream : IStreamRequest<int>;

public sealed class LateLibraryService;

public class DecoratedMediator : IMediator
{
    public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public sealed class LateLibraryMediator : DecoratedMediator;
