using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Warp.Tests.Helpers;

// An application's test context on EF in-memory that Warp's own context shares (rule 2.14): one root for the process.
// EF caches an internal service provider per options shape and per root, so a root per test class would be a cached
// shape each (see EfServiceProviderCaching). The application context here is a test-only shape, so it is built
// uncached, and Warp's own context on this root is the one cached shape. Tests keep their data apart by database name.
internal static class TestInMemoryRoot
{
    public static readonly InMemoryDatabaseRoot Instance = new();

    public static DbContextOptionsBuilder UseSharedInMemoryDatabase(this DbContextOptionsBuilder builder, string databaseName) =>
        builder.UseInMemoryDatabase(databaseName, Instance).Uncached();
}
