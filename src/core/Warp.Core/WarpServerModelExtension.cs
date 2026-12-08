using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Core;

// Carries what WarpServerContext needs to build its model (the schema, the entity configurators and the
// resolved names) on the context's options rather than through its constructor. The server context is
// pooled, and EF only pools a context whose one constructor takes the options alone. It adds no
// services, so it never splits EF's internal service provider: hosts in one process share that provider and
// its model cache, so the model is told apart by ModelKey (WarpModelCacheKeyFactory), not by the provider.
internal sealed class WarpServerModelExtension : IDbContextOptionsExtension
{
    private readonly Lazy<WarpModelInputs> _modelKey;

    public WarpServerModelExtension(WarpConfiguration configuration, IWarpServerModelNames modelNames)
    {
        Configuration = configuration;
        ModelNames = modelNames;
        Info = new ExtensionInfo(this);

        // Once per host, on the first model lookup (resolving the names reads TContext's model). Warp's default
        // names compare by value, so hosts that resolve the same names share one model; another implementation
        // of the public IWarpServerModelNames compares by instance, a model per host.
        _modelKey = new Lazy<WarpModelInputs>(() => new WarpModelInputs(
            configuration.Schema,
            [.. configuration.EntityConfigurators],
            modelNames is IWarpServerModelNamesKey key ? key.NamesKey : modelNames));
    }

    public WarpConfiguration Configuration { get; }

    public IWarpServerModelNames ModelNames { get; }

    public DbContextOptionsExtensionInfo Info { get; }

    public WarpModelInputs ModelKey => _modelKey.Value;

    public void ApplyServices(IServiceCollection services)
    {
    }

    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo : DbContextOptionsExtensionInfo
    {
        public ExtensionInfo(IDbContextOptionsExtension extension)
            : base(extension)
        {
        }

        public override bool IsDatabaseProvider => false;

        public override string LogFragment => string.Empty;

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
        }
    }
}

internal static class WarpServerModelOptions
{
    public static DbContextOptionsBuilder UseWarpServerModel(
        this DbContextOptionsBuilder options,
        WarpConfiguration configuration,
        IWarpServerModelNames modelNames)
    {
        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(
            new WarpServerModelExtension(configuration, modelNames));
        options.ReplaceService<IModelCacheKeyFactory, WarpModelCacheKeyFactory>();

        return options;
    }
}
