using Microsoft.EntityFrameworkCore;

namespace Warp.Core;

/// <summary>
/// Points the Warp server context at the same database as the user's <c>TContext</c>. Implemented
/// by the provider package and registered by <c>opt.UsePostgreSql()</c> / <c>opt.UseSqlServer()</c> / <c>opt.UseSqlite()</c>.
/// The server context is provider-agnostic; the provider supplies the connection (string or data
/// source) pulled from <c>TContext</c>'s registered options, plus any provider tuning.
/// </summary>
public interface IWarpServerContextConfigurator
{
    void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices);

    /// <summary>
    /// Whether the application context configured with <paramref name="applicationOptions"/> runs on this
    /// provider: false when it runs on another one, for example EF Core in-memory in the application's tests.
    /// Warp's own context is then configured from the application context's provider options, on the same
    /// store, and <see cref="Configure"/> is not called. The default is <see langword="true"/>.
    /// </summary>
    /// <param name="applicationOptions">The application context's options as the application configured them.</param>
    /// <returns><see langword="true"/> when the application context runs on this provider.</returns>
    bool Supports(DbContextOptions applicationOptions) => true;
}
