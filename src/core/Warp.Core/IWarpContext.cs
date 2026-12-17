using Microsoft.EntityFrameworkCore;

namespace Warp.Core;

// The context the dashboard query, command and admin services run on (rule 2.14): always a lease of Warp's own
// context, never the application's TContext.
internal interface IWarpContext
{
    DbContext Context { get; }
}

internal sealed class WarpContextHandle : IWarpContext, IDisposable, IAsyncDisposable
{
    private WarpContextHandle(DbContext context)
    {
        Context = context;
    }

    public DbContext Context { get; }

    // The dashboard's own lease of Warp's context, separate from the server's lease in the same scope, with the
    // application's command timeout. The pool restores the default when the lease returns, so a server lease of the
    // same instance never inherits it.
    public static WarpContextHandle Lease<TOwned>(IDbContextFactory<TOwned> factory, int? commandTimeout)
        where TOwned : DbContext
    {
        var context = factory.CreateDbContext();
        if (commandTimeout is { } timeout)
        {
            context.Database.SetCommandTimeout(timeout);
        }

        return new WarpContextHandle(context);
    }

    public void Dispose() => Context.Dispose();

    public ValueTask DisposeAsync() => Context.DisposeAsync();
}
