using Shouldly;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

// The pure halves of the SQLite startup check: what a version, a journal mode and a schema are refused for, and which
// paths and connection strings it recognises as a network share or a read-only open.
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

    [TimedTheory]
    [InlineData(@"\\server\share\app.db", true)]
    [InlineData(@"\\?\UNC\server\share\app.db", true)]
    [InlineData(@"\\?\C:\data\app.db", false)]
    [InlineData(@"\\.\C:\data\app.db", false)]
    [InlineData(@"C:\data\app.db", false)]
    [InlineData("/var/lib/app/app.db", false)]
    public void IsUncPath_Path_IsANetworkShareOnlyForUnc(string path, bool unc)
    {
        SqliteDatabaseFile.IsUncPath(path).ShouldBe(unc);
    }

    [TimedTheory]
    [InlineData("Data Source=app.db;Mode=ReadOnly", true)]
    [InlineData("Data Source=file:app.db?mode=ro", true)]
    [InlineData("Data Source=file:app.db?cache=shared&mode=ro", true)]
    [InlineData("Data Source=app.db", false)]
    [InlineData("Data Source=app.db;Mode=ReadWriteCreate", false)]
    [InlineData("Data Source=file:app.db?mode=rwc", false)]
    public void IsReadOnly_ConnectionString_IsTrueOnlyForAReadOnlyOpen(string connectionString, bool readOnly)
    {
        SqliteDatabaseFile.IsReadOnly(connectionString).ShouldBe(readOnly);
    }
}
