using Shouldly;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

// The pure halves of the SQLite startup check: what a version, a journal mode and a schema are refused for.
[Trait("Category", "NoDb")]
public sealed class SqliteDatabaseCheckTests
{
    [TimedFact]
    public void EnsureVersion_OlderThanUpdateReturning_ThrowsNamingTheMinimum()
    {
        var exception = Should.Throw<InvalidOperationException>(() => SqliteDatabaseCheck.EnsureVersion("3.34.1"));

        exception.Message.ShouldContain("3.35.0");
        exception.Message.ShouldContain("3.34.1");
    }

    [TimedFact]
    public void EnsureVersion_TheMinimum_DoesNotThrow()
    {
        Should.NotThrow(() => SqliteDatabaseCheck.EnsureVersion("3.35.0"));
    }

    [TimedFact]
    public void EnsureJournalMode_Delete_ThrowsNamingThePragma()
    {
        var exception = Should.Throw<InvalidOperationException>(() => SqliteDatabaseCheck.EnsureJournalMode("delete", "app.db"));

        exception.Message.ShouldContain("PRAGMA journal_mode=WAL;");
    }

    [TimedFact]
    public void EnsureSchema_Warp_ThrowsNamingTheSetting()
    {
        var exception = Should.Throw<InvalidOperationException>(() => SqliteDatabaseCheck.EnsureSchema("warp"));

        exception.Message.ShouldContain("opt.Schema = null");
    }
}
