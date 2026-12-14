namespace Warp.Tests.Fixtures;

/// <summary>
/// Skips ONE test of a generated base when it runs on SQLite, with a reason. For a whole base, set
/// <c>[GenerateDatabaseTests(SkipSqlite = "reason")]</c> instead. The reason must name what SQLite does not support
/// (the provider's support matrix), so the skip list can be reviewed: grep for <c>SqliteSkip.When</c>.
/// </summary>
public static class SqliteSkip
{
    /// <summary>Skips the calling test when <paramref name="fixture"/> is the SQLite fixture.</summary>
    /// <param name="fixture">The test class's database fixture.</param>
    /// <param name="reason">Why the test cannot run on SQLite.</param>
    public static void When(IDatabaseFixture fixture, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        Assert.SkipWhen(fixture is SqliteClassFixture, $"SQLite: {reason}");
    }
}
