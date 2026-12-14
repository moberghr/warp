using Microsoft.EntityFrameworkCore;

namespace Warp.Core;

// What a scope hands out as IWarpServerContext: the scope's lease of Warp's own context, behind an object that is not
// disposable. The DI container disposes every IDisposable a factory registration returns, once per registration, so
// mapping IWarpServerContext to the context itself made a scope dispose its lease twice. The first dispose returns it
// to the pool; when another scope leased it before the second, the second returned it again while that scope used it,
// and the next lease got the same instance: two workers on one connection, and a claim lost in Processing until stale
// recovery. Only the scoped WarpContext<TContext> registration owns the lease. Guard:
// WarpServerContextPoolTests.ServerContext_LeasedByAnotherScopeWhileItsScopeEnds_IsNeverHandedToTwoLeasesAtOnce.
internal sealed class WarpServerContextView(DbContext context) : IWarpServerContext
{
    public DbContext Context { get; } = context;
}
