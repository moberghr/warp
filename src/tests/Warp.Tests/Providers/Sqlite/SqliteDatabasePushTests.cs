using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Provider.Sqlite;
using Warp.Worker;

namespace Warp.Tests.Providers.Sqlite;

// SQLite has no cross-process notification, so the provider registers no notification transport and database push is
// refused at registration (spec D5), with a message that names the SQLite provider rather than asking for one.
[Trait("Category", "NoDb")]
public sealed class SqliteDatabasePushTests
{
    [TimedFact]
    public void UseDatabasePush_AfterUseSqlite_ThrowsSayingTheSqliteProviderHasNoPush()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseSqlite("Data Source=app.db"));

        var exception = Should.Throw<InvalidOperationException>(() => services.AddWarp<TestContext>(x =>
        {
            x.Schema = null;
            x.UseSqlite();
            x.UseDatabasePush();
        }));

        exception.Message.ShouldContain("The SQLite provider (opt.UseSqlite()) has no database push");
    }
}
