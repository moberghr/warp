using System.Runtime.CompilerServices;
using Warp.Core.Handlers;

// The mediator lives in Warp.Mediator since 11.0. A library compiled against an earlier Warp.Core, and a stored type
// name that mentions one of these, still find them here. Guard: TypeForwardTests.
[assembly: TypeForwardedTo(typeof(IMediator))]
[assembly: TypeForwardedTo(typeof(IRequest<>))]
[assembly: TypeForwardedTo(typeof(IRequestHandler<,>))]
[assembly: TypeForwardedTo(typeof(IStreamRequest<>))]
[assembly: TypeForwardedTo(typeof(IStreamRequestHandler<,>))]
[assembly: TypeForwardedTo(typeof(IPipelineBehavior<,>))]
[assembly: TypeForwardedTo(typeof(RequestHandlerDelegate<,>))]
[assembly: TypeForwardedTo(typeof(IStreamPipelineBehavior<,>))]
[assembly: TypeForwardedTo(typeof(StreamHandlerDelegate<,>))]
[assembly: TypeForwardedTo(typeof(ISendScopeBypass))]
[assembly: TypeForwardedTo(typeof(ISendScopeInitializer))]
[assembly: TypeForwardedTo(typeof(Unit))]
[assembly: TypeForwardedTo(typeof(WarpMediatorOptions))]
