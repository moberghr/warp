namespace Warp.Core.Handlers;

internal sealed class Mediator : IMediator
{
    private readonly IServiceProvider _provider;

    public Mediator(IServiceProvider provider)
    {
        _provider = provider;
    }

    public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        var requestType = request.GetType();

        return MediatorDispatcher.ExecuteRequestHandler<TResponse>(request, requestType, _provider, cancellationToken);
    }

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        var requestType = request.GetType();

        return MediatorDispatcher.ExecuteStreamHandler<TResponse>(request, requestType, _provider, cancellationToken);
    }
}
