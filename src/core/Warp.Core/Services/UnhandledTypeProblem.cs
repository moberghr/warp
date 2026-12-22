namespace Warp.Core.Services;

/// <summary>Why a server cannot run the unfinished jobs of a type (#558).</summary>
internal enum UnhandledTypeProblem
{
    /// <summary>The stored job or message type is not in the application (renamed or removed).</summary>
    TypeNotFound = 1,

    /// <summary>The type is there, but no handler of it is registered.</summary>
    NoHandler = 2,

    /// <summary>A routed message's handler class is not in the application (renamed or removed).</summary>
    HandlerNotFound = 3,
}
