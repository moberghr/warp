using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;

namespace Warp.Core;

// Warp's own context (rule 2.14): the runtime-only mirror of the Warp model that all of Warp's own DB work runs
// on — the worker fetch/execute path, the server tasks and the background-service host (as IWarpServerContext),
// and the dashboard query, command and admin services and the AddWarp background writers (as IWarpContext, #344).
// Registered by AddWarp in every process and pooled: a scope leases one per abstraction it resolves. Maps to the
// same physical tables as TContext by pinning resolved names from IWarpServerModelNames, so a naming convention on
// TContext is honoured without replaying it, and the context never resolves TContext itself. Excluded from
// migrations: TContext remains the schema owner.
internal sealed class WarpContext<TContext> : DbContext, IWarpServerContext
    where TContext : DbContext
{
    private readonly WarpServerModelExtension _model;

    // The only constructor, taking the options alone: the context is pooled, and EF pools only that shape. What
    // the model needs travels on the options (UseWarpServerModel).
    public WarpContext(DbContextOptions<WarpContext<TContext>> options)
        : base(options)
    {
        _model = options.FindExtension<WarpServerModelExtension>()
            ?? throw new InvalidOperationException(
                "The Warp context's options carry no model configuration; register it with UseWarpServerModel.");
    }

    public DbContext Context => this;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Mirror TContext's full model build, then pin the resolved physical names so this context maps to the same
        // tables.
        WarpMirrorModel.Apply(modelBuilder, _model.Configuration, _model.ModelNames);

        // The run id guards single-worker finalization, which saves the claimed row through this context (#347): a
        // job taken back and claimed again carries another run id, so the save updates nothing. It adds no
        // statement, only a predicate on the update. The dashboard's tracked job saves carry it too, and there it
        // is always true: each of them (DeleteJob, RequeueJob and its parent, BulkRequeueJobs' parent) saves a row
        // its own transaction row-locked before reading it, so the run id cannot move in between, and the
        // predicate changes neither the rows the update locks nor their order (guard: JobSaveUnderRowLockTests).
        // Never on the application's TContext model, where it would apply to every EF update of a job the host
        // makes (RunIdConcurrencyTokenTests).
        modelBuilder.Entity<Job>().Property(x => x.RunId).IsConcurrencyToken();

        // The cancellation mode guards the same save (#490): a job deleted while it ran is marked on its row only,
        // and a failed or requeued attempt that did not see the mark must not be written over it. The tracked saves
        // named above hold the row lock here too. The Orchestrator's parent save does not: it leaves a message
        // deleted between its read and its save for its next pass (Orchestrator.SaveUnchangedParentsAsync).
        modelBuilder.Entity<Job>().Property(x => x.CancellationMode).IsConcurrencyToken();
    }
}
