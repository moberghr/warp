using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

public sealed class RegisteredOnceMessage : IMessage;

public sealed class RegisteredOnceHandler : IMessageHandler<RegisteredOnceMessage>
{
    public Task HandleAsync(RegisteredOnceMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
}

// Public and not nested: the generator registers only such behaviours by itself.
public sealed class RegisteredOnceBehavior : IPipelineBehavior<RegisteredOnceMessage, Unit>
{
    public Task<Unit> HandleAsync(
        RegisteredOnceMessage request,
        RequestHandlerDelegate<RegisteredOnceMessage, Unit> next,
        CancellationToken cancellationToken) => next(request, cancellationToken);
}
