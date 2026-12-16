using Microsoft.EntityFrameworkCore;
using Warp.Core;

namespace Warp.Tests.Helpers;

// IWarpContext over a context the test owns (rule 2.14), for a service or writer built by hand without AddWarp. Never
// disposes it.
internal sealed class TestWarpContext : IWarpContext
{
    public TestWarpContext(DbContext context) => Context = context;

    public DbContext Context { get; }
}
