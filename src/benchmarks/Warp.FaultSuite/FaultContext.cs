using Microsoft.EntityFrameworkCore;

namespace Warp.FaultSuite;

/// <summary>
/// The application context of every suite process. Its one table of its own is the outbox scenario's
/// <see cref="FaultOrder"/>; <c>AddWarp</c> adds Warp's model to it, and the controller creates the schema from it.
/// </summary>
public sealed class FaultContext : DbContext
{
    public FaultContext(DbContextOptions<FaultContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<FaultOrder>()
            .HasKey(x => x.Id);
}
