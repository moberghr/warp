using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core;
using Warp.Provider.Sqlite;
using Warp.Tests.Helpers;
using Warp.Tests.Observability;
using Warp.Worker;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// Warp's own contexts on SQLite with the default schema log no SchemaConfiguredWarning: SQLite ignores the schema, as
/// documented, so the warning would be one line per Warp entity at every process start. The application context type
/// is this class's own, so the two Warp contexts build their models here (EF caches a model per context type) and the
/// validation that would log runs in the test.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteSchemaWarningTests : IAsyncLifetime
{
    private const string Category = "Microsoft.EntityFrameworkCore.Model.Validation";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"schema_{Guid.NewGuid():N}");
    private readonly CapturingLoggerProvider _logs = new();

    private string ConnectionString => $"Data Source={Path.Combine(_directory, "warp.db")}";

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearPool(new SqliteConnection(ConnectionString));
        Directory.Delete(_directory, recursive: true);

        return ValueTask.CompletedTask;
    }

    [TimedFact]
    public void Model_ServerContextWithTheDefaultSchema_LogsNoSchemaWarning()
    {
        using var provider = Build();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        _ = context.Model;

        SchemaWarnings().ShouldBeEmpty();
    }

    [TimedFact]
    public void Model_WarpContextWithTheDefaultSchema_LogsNoSchemaWarning()
    {
        using var provider = Build();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;

        _ = context.Model;

        SchemaWarnings().ShouldBeEmpty();
    }

    private IEnumerable<string> SchemaWarnings() =>
        _logs.Logs
            .Where(x => string.Equals(x.Category, Category, StringComparison.Ordinal))
            .Where(x => x.Message.Contains("does not support schemas", StringComparison.Ordinal))
            .Select(x => x.Message);

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));

        // The application's context keeps logging the warning (its logging is the application's), and Warp builds that
        // model too to read its names; muted here so only Warp's own contexts can log it.
        services.AddDbContext<SchemaWarningContext>(x => x
            .UseSqlite(ConnectionString)
            .ConfigureWarnings(y => y.Ignore(SqliteEventId.SchemaConfiguredWarning))
            .Uncached());
        services.AddWarpServer<SchemaWarningContext>(x => x.UseSqlite());

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private sealed class SchemaWarningContext : DbContext
    {
        public SchemaWarningContext(DbContextOptions<SchemaWarningContext> options)
            : base(options)
        {
        }
    }
}
