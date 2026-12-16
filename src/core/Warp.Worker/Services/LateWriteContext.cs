using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core;

namespace Warp.Worker.Services;

// The server context a host's stop opens for what a handler that outlives it still has to write (#446).
internal static class LateWriteContext
{
    /// <summary>
    /// Leases a context that keeps working once the host's service provider is disposed. Disposing the returned
    /// scope gives it back.
    /// </summary>
    public static IServiceScope Open(IServiceScopeFactory scopeFactory, out DbContext context)
    {
        var scope = scopeFactory.CreateScope();
        try
        {
            context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

            SetUp(context);

            return scope;
        }
        catch
        {
            scope.Dispose();

            throw;
        }
    }

    // EF builds a context's services, and one logger per category, on first use, from the host's provider and its
    // logger factory. The pool hands out a new context when every used one is leased (a server task running at that
    // moment), and one used before may have made only some of its loggers. So all that a late write can need is made
    // now; no database call.
    private static void SetUp(DbContext context)
    {
        _ = context.Model;

        // Commands and transactions: context.Database resolves its services, a command logger among them, on its first call.
        _ = ((IDatabaseFacadeDependenciesAccessor)context.Database).Dependencies;
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Database.Connection>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Database.Transaction>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Database.Command>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Query>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.ChangeTracking>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Update>>();
    }
}
