using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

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
        var options = context.GetService<IDbContextOptions>();

        // Warp's own contexts: the inputs travel on the options (UseWarpServerModel), computed once per host.
        var model = options.FindExtension<WarpServerModelExtension>();
        if (model != null)
        {
            return new WarpModelCacheKey(context.GetType(), designTime, model.ModelKey);
        }

        // The application's context, whose model WarpModelCustomizer completes from the host's configuration: the
        // host's inputs, computed once by AddWarp. Looked up directly on the application provider rather than through
        // context.GetService, which throws for an absent service. Absent (options carrying this factory built outside
        // an AddWarp provider), the key is EF's default one: the context type alone.
        var key = options.FindExtension<CoreOptionsExtension>()
            ?.ApplicationServiceProvider
            ?.GetService(typeof(WarpApplicationModelKey)) as WarpApplicationModelKey;

        return new WarpModelCacheKey(context.GetType(), designTime, key?.Inputs);
    }

    private sealed record WarpModelCacheKey(Type ContextType, bool DesignTime, WarpModelInputs? Inputs);
}
