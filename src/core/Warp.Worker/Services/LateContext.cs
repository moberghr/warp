using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core;

namespace Warp.Worker.Services;

internal static class LateContext
{
    /// <summary>
    /// The scope's server context, ready to write once the host's service provider is disposed (#446). EF sets a
    /// context's parts up on their first use and takes their loggers from that provider then, so on a context the
    /// pool has just created both parts a late write needs, the change tracker and the connection, are touched
    /// while the provider is alive. Neither opens the connection.
    /// </summary>
    public static DbContext Open(IServiceScope scope)
    {
        var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        context.ChangeTracker.Clear();
        _ = context.Database.GetDbConnection();

        return context;
    }
}
