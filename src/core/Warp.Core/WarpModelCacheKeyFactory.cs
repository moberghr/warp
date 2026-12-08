using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Warp.Core;

// EF caches one model per context type unless the model cache key says otherwise, and the cache lives in EF's
// internal service provider, which every host in a process shares (Warp's contexts keep one options shape,
// rule 2.14). A model built from per-host inputs must carry them in its key, or the second host in a process
// with another schema, names or entity configurators gets the first host's model and writes to its tables.
// Keyed by value, not by host: two hosts with the same inputs share one model (a test process builds hundreds).
internal sealed class WarpModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime)
    {
        // Warp's own contexts: the inputs travel on the options (UseWarpServerModel), the key is computed once.
        var model = context.GetService<IDbContextOptions>().FindExtension<WarpServerModelExtension>();
        if (model != null)
        {
            return new WarpModelCacheKey(context.GetType(), designTime, model.ModelKey);
        }

        // The application's context, whose model WarpModelCustomizer completes from the host's configuration.
        var configuration = context.GetService<IOptions<WarpConfiguration>>()?.Value;

        return new WarpModelCacheKey(
            context.GetType(),
            designTime,
            configuration == null ? null : new WarpModelInputs(configuration.Schema, [.. configuration.EntityConfigurators], null));
    }

    private sealed record WarpModelCacheKey(Type ContextType, bool DesignTime, WarpModelInputs? Inputs);
}
