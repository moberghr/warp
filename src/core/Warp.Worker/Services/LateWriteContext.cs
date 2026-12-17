using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core;
using Warp.Core.Data;

namespace Warp.Worker.Services;

// The server context a host's stop opens for what a handler that outlives it still has to write (#446).
internal static class LateWriteContext
{
    // Leases a context that keeps working once the host's service provider is disposed: leased AND set up now, since the
    // pool may hand out a context never used, or one that made only some of its loggers. Disposing the returned
    // scope gives it back.
    public static IServiceScope Open(IServiceScopeFactory scopeFactory, out DbContext context)
    {
        var scope = scopeFactory.CreateScope();
        try
        {
            context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

            LateWriteSetUp.Prepare(context);

            return scope;
        }
        catch
        {
            scope.Dispose();

            throw;
        }
    }
}
