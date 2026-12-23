using Warp.Core.Handlers;

namespace Warp.Mediator.Tests.Library;

public sealed class LibraryPing : IRequest<string>;

public sealed class LibraryPingHandler : IRequestHandler<LibraryPing, string>
{
    public Task<string> HandleAsync(LibraryPing request, CancellationToken cancellationToken) =>
        Task.FromResult("library");
}
