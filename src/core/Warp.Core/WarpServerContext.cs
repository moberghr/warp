using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;

namespace Warp.Core;

// A Warp-owned, runtime-only mirror of the Warp model used for all autonomous server-internal DB
// work (worker fetch/complete, server tasks, background-service host), so that work carries its own
// (quiet) ILoggerFactory instead of polluting the user's command logs. Maps to the same physical
// tables as TContext by pinning resolved names from IWarpServerModelNames — so a naming convention
// on TContext is honoured without replaying it, and the context never resolves TContext itself.
// Excluded from migrations: TContext remains the schema owner.
internal sealed class WarpServerContext<TContext> : DbContext, IWarpServerContext
    where TContext : DbContext
{
    private readonly WarpServerModelExtension _model;

    // The only constructor, taking the options alone: the context is pooled (AddServerHostCore), and EF
    // pools only that shape. What the model needs travels on the options (UseWarpServerModel).
    public WarpServerContext(DbContextOptions<WarpServerContext<TContext>> options)
        : base(options)
    {
        _model = options.FindExtension<WarpServerModelExtension>()
            ?? throw new InvalidOperationException(
                "The Warp server context's options carry no model configuration; register it with UseWarpServerModel.");
    }

    public DbContext Context => this;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Mirror TContext's full model build, then pin the resolved physical names so the server context maps
        // to the same tables.
        WarpMirrorModel.Apply(modelBuilder, _model.Configuration, _model.ModelNames);

        // The run id guards single-worker finalization, which saves the claimed row through this context
        // (#347): a job taken back and claimed again carries another run id, so the save updates nothing.
        // Only here, where Warp owns every job write: on the application's context it applied to every EF
        // update of a job (the dashboard's bulk requeue included) and made two concurrent bulk requeues
        // deadlock on SQL Server. It adds no statement, only a predicate on the update.
        modelBuilder.Entity<Job>().Property(x => x.RunId).IsConcurrencyToken();
    }
}
