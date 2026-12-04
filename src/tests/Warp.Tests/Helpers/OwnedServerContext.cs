using Microsoft.EntityFrameworkCore;
using Warp.Core;

namespace Warp.Tests.Helpers;

/// <summary>
/// An <see cref="IWarpServerContext"/> over a context the test built itself (never resolved from DI), disposed with the
/// scope that owns it. Stands in for the server's own context where a test has no server-context provider registered,
/// so code that must not resolve the host's <c>TContext</c> can be checked for exactly that.
/// </summary>
internal sealed class OwnedServerContext : IWarpServerContext, IAsyncDisposable
{
    public OwnedServerContext(DbContext context) => Context = context;

    public DbContext Context { get; }

    public ValueTask DisposeAsync() => Context.DisposeAsync();
}
