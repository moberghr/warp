using Warp.Core;
using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

/// <summary>
/// Publishes one more job of its own type, unless it is that one (<see cref="Republished"/>), and saves it, as a handler
/// must: the worker does not save a handler's context.
/// </summary>
public class PublishOneOfItsOwnTypeRequest : IJob
{
    public bool Republished { get; set; }
}

public class PublishOneOfItsOwnTypeHandler : IJobHandler<PublishOneOfItsOwnTypeRequest>
{
    private readonly IPublisher _publisher;

    public PublishOneOfItsOwnTypeHandler(IPublisher publisher)
    {
        _publisher = publisher;
    }

    public async Task HandleAsync(PublishOneOfItsOwnTypeRequest message, CancellationToken cancellationToken)
    {
        if (message.Republished)
        {
            return;
        }

        await _publisher.Enqueue(new PublishOneOfItsOwnTypeRequest { Republished = true });
        await _publisher.SaveChangesAsync(cancellationToken);
    }
}
