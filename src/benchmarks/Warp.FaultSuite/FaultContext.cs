using Microsoft.EntityFrameworkCore;

namespace Warp.FaultSuite;

/// <summary>
/// The application context of every suite process. It has no tables of its own: <c>AddWarp</c> adds Warp's
/// model to it, and the controller creates the schema from it.
/// </summary>
public sealed class FaultContext : DbContext
{
    public FaultContext(DbContextOptions<FaultContext> options)
        : base(options)
    {
    }
}
