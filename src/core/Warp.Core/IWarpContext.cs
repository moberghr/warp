using Microsoft.EntityFrameworkCore;

namespace Warp.Core;

// The context the dashboard query, command and admin services run on (rule 2.14): a lease of Warp's own context when
// the provider supports TContext's options, otherwise the scoped TContext itself (an application's tests on EF
// in-memory or SQLite, or a host without a provider package), which is how those services behaved before #344.
internal interface IWarpContext
{
    DbContext Context { get; }

    // True for a lease of Warp's own context: only Warp's services of the scope track anything in it.
    bool IsLeased { get; }
}

internal sealed class WarpContextHandle : IWarpContext, IDisposable, IAsyncDisposable
{
    // A context someone else owns (the scoped TContext): never disposed here.
    public WarpContextHandle(DbContext context)
    {
        Context = context;
    }

    private WarpContextHandle(DbContext context, bool leased)
    {
        Context = context;
        IsLeased = leased;
    }

    public DbContext Context { get; }

    public bool IsLeased { get; }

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

        return new WarpContextHandle(context, leased: true);
    }

    public void Dispose()
    {
        if (IsLeased)
        {
            Context.Dispose();
        }
    }

    public ValueTask DisposeAsync() => IsLeased ? Context.DisposeAsync() : ValueTask.CompletedTask;
}
