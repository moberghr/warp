namespace Warp.Core;

// The inputs WarpModelCustomizer completes the application's context model from (the host's schema and entity
// configurators), computed once per host. Registered by AddWarp; WarpModelCacheKeyFactory reads it on every
// application context's model lookup, so that lookup allocates the key and nothing else.
internal sealed class WarpApplicationModelKey
{
    public WarpApplicationModelKey(WarpConfiguration configuration)
    {
        Inputs = new WarpModelInputs(configuration.Schema, [.. configuration.EntityConfigurators], null);
    }

    public WarpModelInputs Inputs { get; }
}
