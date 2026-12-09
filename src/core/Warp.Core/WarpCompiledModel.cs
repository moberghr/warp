using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Warp.Core;

// An application context on an EF Core compiled model (dotnet ef dbcontext optimize, used through UseModel or
// EF's assembly-level DbContextModel attribute). Its model is frozen when it is generated: WarpModelCustomizer does
// not run at runtime, so Warp's entities, the EntityConfigurators' contributions and the schema are whatever they
// were at generation. Warp's own contexts are always built at runtime (WarpMirrorModel) from the running Warp and
// configuration, with names mirrored from this model (rule 2.14), so a stale compiled model shows as an entity or a
// property Warp's model has and the compiled one lacks: a Warp upgrade that added one, or a configurator added or
// changed since. Checked once at startup (WarpModelValidationService), never on a hot path.
internal static class WarpCompiledModel
{
    // A model EF builds at runtime is a RuntimeModel itself; a compiled model is the generated subclass of it.
    public static bool IsCompiled(IModel model)
    {
        return model.GetType() != typeof(RuntimeModel);
    }

    public static void EnsureContainsWarpModel(DbContext context, IModel warpModel)
    {
        var model = context.Model;
        var missing = new List<string>();
        foreach (var warpEntity in warpModel.GetEntityTypes())
        {
            var entity = model.FindEntityType(warpEntity.Name);
            if (entity is null)
            {
                missing.Add(warpEntity.DisplayName());
                continue;
            }

            missing.AddRange(warpEntity.GetProperties()
                .Where(x => entity.FindProperty(x.Name) is null)
                .Select(x => $"{warpEntity.DisplayName()}.{x.Name}"));
        }

        if (missing.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"'{context.GetType().Name}' uses an EF Core compiled model that is missing part of Warp's model: "
            + $"{string.Join(", ", missing)}. A compiled model is frozen when it is generated, and Warp cannot add "
            + "its entities to it at runtime. Regenerate it (dotnet ef dbcontext optimize) with AddWarp registered "
            + "in the design-time host, after every Warp upgrade and after changing WarpConfiguration.Schema or "
            + "EntityConfigurators.");
    }
}
