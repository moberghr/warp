using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Warp.Tests.Helpers;

// An application's test context on EF in-memory that Warp's own context shares (rule 2.14): one root for the process.
// EF caches an internal service provider per options shape and per root, process-wide, and throws past twenty; the
// NoDb run is at twenty. So the application context here is kept out of EF's cache, as WarpModelCachePerHostTests
// does, and only Warp's own context on this root adds a cached provider. Tests keep their data apart by database name.
internal static class TestInMemoryRoot
{
    public static readonly InMemoryDatabaseRoot Instance = new();

    public static DbContextOptionsBuilder UseSharedInMemoryDatabase(this DbContextOptionsBuilder builder, string databaseName) =>
        builder.UseInMemoryDatabase(databaseName, Instance)
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
}
