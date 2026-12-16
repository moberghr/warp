using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Warp.Tests.Core;

// No service-provider caching: EF keeps one per options shape process-wide and throws past twenty, so three dummy
// providers here would fail an unrelated NoDb test that runs later.
// §8.27: the INCLUDE of the client event index is set through the providers' annotation names, which no compiler checks.
// The schema each provider really generates is what counts.
[Trait("Category", "NoDb")]
public class ClientEventIndexTests
{
    [Fact]
    public void PostgreSql_IndexCarriesWhatAFrontendsPageCountsBy()
    {
        var options = new DbContextOptionsBuilder<TestContext>()
            .UseNpgsql("Host=dummy")
            .UseSnakeCaseNamingConvention()
            .EnableServiceProviderCaching(false)
            .Options;

        Index(options, "ix_client_event_log_application_timestamp_type").ShouldEndWith("(application, timestamp, type) INCLUDE (session_id, release, fingerprint);");
    }

    [Fact]
    public void SqlServer_IndexCarriesWhatAFrontendsPageCountsBy()
    {
        var options = new DbContextOptionsBuilder<TestContext>()
            .UseSqlServer("Server=dummy")
            .EnableServiceProviderCaching(false)
            .Options;

        Index(options, "IX_ClientEventLog_Application_Timestamp_Type").ShouldEndWith("([Application], [Timestamp], [Type]) INCLUDE ([SessionId], [Release], [Fingerprint]);");
    }

    [Fact]
    public void Sqlite_HasNoInclude()
    {
        var options = new DbContextOptionsBuilder<TestContext>()
            .UseSqlite("Data Source=dummy")
            .EnableServiceProviderCaching(false)
            .Options;

        Index(options, "IX_ClientEventLog_Application_Timestamp_Type").ShouldEndWith("(\"Application\", \"Timestamp\", \"Type\");");
    }

    private static string Index(DbContextOptions<TestContext> options, string name)
    {
        using var context = new TestContext(options);

        return context.Database.GenerateCreateScript()
            .Split('\n')
            .Select(x => x.Trim())
            .Single(x => x.Contains("CREATE INDEX", StringComparison.Ordinal) && x.Contains(name, StringComparison.Ordinal));
    }
}
