using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// Not a regression test: the upgrade of a database that holds client events from before the fingerprint column, the
/// release table and the covering index (§8.27/§8.29). The schema is put back to the one before, filled, and upgraded
/// with the operations and SQL `dotnet ef migrations add` would produce, each statement timed. Then old rows must still
/// be read, and new ones written. Explicit, so it never runs in CI:
/// <c>dotnet test ... -- --filter-class "*ClientSchemaUpgrade*" --explicit only</c>. The statements and times go to the
/// test output and to <c>warp-client-upgrade.txt</c> in the temp directory.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class ClientSchemaUpgradeTestsBase : IAsyncLifetime
{
    // Seeding is genuinely slow; this budget is for an explicit measurement, never a flake fix.
    private const int Budget = 1_800_000;
    private const int EventsPerApp = 100_000;
    private const string App = "shop-web";

    private readonly IDatabaseFixture _fixture;

    protected ClientSchemaUpgradeTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public async ValueTask DisposeAsync()
    {
        await using var ctx = _fixture.CreateContext();
        ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await ctx.Set<ClientEventLog>().ExecuteDeleteAsync(CancellationToken.None);
        await _fixture.ResetAsync();
    }

    [TimedFact(Budget, Explicit = true)]
    public async Task Upgrade_WithStoredEvents_KeepsThemReadable_AndWritesTheNewColumns()
    {
        var report = new StringBuilder();
        await using var current = _fixture.CreateContext();
        current.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await using var before = new BeforeContext(BeforeOptions(current));
        report.AppendLine(CultureInfo.InvariantCulture, $"#### {_fixture.GetType().Name}");

        await ApplyAsync(report, "back to the schema before", current, Differences(current, current, before), before);

        var now = DateTime.UtcNow;
        var oldError = await SeedAsync(before, now);
        var upgrade = Differences(current, before, current);
        List<string> expected =
        [
            "AddColumnOperation ClientEventLog.Fingerprint",
            "CreateTableOperation ErrorGroupRelease",
            "CreateIndexOperation ClientEventLog(Application,Fingerprint,Timestamp)",
            "CreateIndexOperation ErrorGroupRelease(ErrorGroupId)",
            "CreateIndexOperation ClientEventLog(Application,Timestamp,Type)",
            "DropIndexOperation ClientEventLog",
        ];
        upgrade.Select(Describe).ShouldBe(expected, ignoreOrder: true);

        // EF puts every drop first. In its one transaction the order does not matter: the new column already locks the table
        // until the commit. The release note's split for a large table builds the indexes outside a transaction and drops
        // the old one last: applied here in that order.
        var drop = upgrade[0].ShouldBeOfType<DropIndexOperation>();
        drop.Name.ShouldEndWith("_timestamp", Case.Insensitive);
        List<MigrationOperation> ordered = [.. upgrade.Skip(1), drop];

        await ApplyAsync(report, $"upgrade with {EventsPerApp * 2:N0} stored events", current, ordered, current);

        // Old rows: kept, without a fingerprint, and still found for their issue.
        (await current.Set<ClientEventLog>().CountAsync(Ct)).ShouldBe(EventsPerApp * 2);
        (await current.Set<ClientEventLog>().CountAsync(x => x.Fingerprint != null, Ct)).ShouldBe(0);
        var fingerprint = ErrorFingerprint.ComputeForOccurrence(
            ErrorOccurrenceFactory.FromError(ErrorSource.Client, oldError.Name, oldError.Message, oldError.Stack, oldError.Url ?? string.Empty, traceId: null, App, oldError.Timestamp),
            [.. new WarpConfiguration().InAppNamespaceDenylist]);
        var service = new ClientApplicationQueryService(_fixture.CreateContext(), TimeProvider.System, Options.Create(new WarpConfiguration()));
        (await service.GetIssueEvents(App, fingerprint, Ct)).ShouldNotBeEmpty();

        // New rows: the flusher stores the fingerprint, and the aggregator the release.
        var record = new ClientEventRecord { Application = App, Type = ClientEventType.Error, Name = oldError.Name, Message = oldError.Message, Stack = oldError.Stack, Url = oldError.Url, Release = "2.0", Timestamp = now };
        await ClientEventFlusher<TestContext>.PersistBatchAsync(_fixture.CreateContext(), [record], new ClientEventCardinality(100, 100, 100), new WarpConfiguration(), TimeProvider.System, Ct);
        await new ErrorGroupAggregator<TestContext>(
            new TestServerContext(_fixture.CreateContext()),
            Options.Create(new WarpServerConfiguration()),
            TimeProvider.System,
            TestNotifiers.EmptyDispatcher(),
            new ClientIssueAdmissions(),
            NullLogger<ErrorGroupAggregator<TestContext>>.Instance).ExecuteAsync(Ct);

        (await _fixture.CreateContext().Set<ClientEventLog>().SingleAsync(x => x.Fingerprint != null, Ct)).Fingerprint.ShouldBe(fingerprint);
        (await _fixture.CreateContext().Set<ErrorGroupRelease>().SingleAsync(Ct)).Release.ShouldBe("2.0");
        (await service.GetOverview(App, Ct)).ShouldNotBeNull().Issues.ShouldHaveSingleItem().SessionsAffected.ShouldBeGreaterThan(1);

        Xunit.TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        await File.AppendAllTextAsync(Path.Combine(Path.GetTempPath(), "warp-client-upgrade.txt"), report.ToString(), Ct);
    }

    private static string Describe(MigrationOperation operation)
        => operation switch
        {
            AddColumnOperation x => $"{x.GetType().Name} {Pascal(x.Table)}.{Pascal(x.Name)}",
            CreateTableOperation x => $"{x.GetType().Name} {Pascal(x.Name)}",
            CreateIndexOperation x => $"{x.GetType().Name} {Pascal(x.Table)}({string.Join(',', x.Columns.Select(Pascal))})",
            DropIndexOperation x => $"{x.GetType().Name} {Pascal(x.Table!)}",
            _ => operation.GetType().Name,
        };

    // The snake_case names of PostgreSQL, compared as the PascalCase of the other two.
    private static string Pascal(string name)
        => string.Concat(name.Split('_').Select(x => x.Length == 0 ? x : char.ToUpperInvariant(x[0]) + x[1..]));

    private static IReadOnlyList<MigrationOperation> Differences(DbContext generator, DbContext from, DbContext to)
        => generator.GetService<IMigrationsModelDiffer>().GetDifferences(
            from.GetService<IDesignTimeModel>().Model.GetRelationalModel(),
            to.GetService<IDesignTimeModel>().Model.GetRelationalModel());

    private static async Task ApplyAsync(StringBuilder report, string title, DbContext target, IReadOnlyList<MigrationOperation> operations, DbContext to)
    {
        var commands = target.GetService<IMigrationsSqlGenerator>().Generate(operations, to.GetService<IDesignTimeModel>().Model);
        report.AppendLine(CultureInfo.InvariantCulture, $"-- {title}");
        await target.Database.OpenConnectionAsync(Ct);
        foreach (var command in commands)
        {
            var watch = Stopwatch.StartNew();
            await target.GetService<IMigrationCommandExecutor>().ExecuteNonQueryAsync([command], target.GetService<IRelationalConnection>(), Ct);
            report.AppendLine(CultureInfo.InvariantCulture, $"   {watch.Elapsed.TotalMilliseconds,8:F0} ms  {command.CommandText.Trim().ReplaceLineEndings(" ")}");
        }
    }

    private static async Task<ClientEventLog> SeedAsync(BeforeContext before, DateTime now)
    {
        ClientEventLog? error = null;
        for (var from = 0; from < EventsPerApp; from += 5_000)
        {
            await using var ctx = new BeforeContext(BeforeOptions(before));
            ctx.ChangeTracker.AutoDetectChangesEnabled = false;
            for (var i = from; i < from + 5_000; i++)
            {
                foreach (var app in new[] { App, "admin-web" })
                {
                    var row = new ClientEventLog
                    {
                        Application = app,
                        Type = i % 10 == 0 ? ClientEventType.Error : ClientEventType.Request,
                        Name = i % 10 == 0 ? "TypeError" : "GET",
                        Message = $"failed to render item {i % 7}",
                        Stack = i % 10 == 0 ? $"TypeError: failed\n    at render (https://shop.example/assets/app-{i % 7}.js:1:{i % 7})" : null,
                        Url = $"/page/{i % 7}",
                        SessionId = $"{app}-{i / 50}",
                        Release = "1.0",
                        Timestamp = now.AddSeconds(-(EventsPerApp - i)),
                        ReceivedAt = now,
                        ExpireAt = now.AddDays(7),
                    };
                    ctx.Add(row);
                    if (string.Equals(app, App, StringComparison.Ordinal) && row.Type == ClientEventType.Error)
                    {
                        error = row;
                    }
                }
            }

            await ctx.SaveChangesAsync(Ct);
        }

        return error!;
    }

    private static DbContextOptions<BeforeContext> BeforeOptions(DbContext current)
    {
        var builder = new DbContextOptionsBuilder<BeforeContext>();
        var connection = current.Database.GetConnectionString();
        _ = current.Database.ProviderName switch
        {
            "Npgsql.EntityFrameworkCore.PostgreSQL" => builder.UseNpgsql(connection).UseSnakeCaseNamingConvention(),
            "Microsoft.EntityFrameworkCore.SqlServer" => builder.UseSqlServer(connection),
            _ => builder.UseSqlite(connection),
        };

        return builder.Options;
    }

    /// <summary>The model before the change: no fingerprint, no release table, and the plain (Application, Timestamp) index.</summary>
    private sealed class BeforeContext(DbContextOptions<BeforeContext> options) : DbContext(options)
    {
        // As TestContext declares it, so its table keeps the same name. EF reads it, nothing else does.
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "EF names the table after it.")]
        public DbSet<TestLog> TestLogs => Set<TestLog>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyWarpModel("warp");
            modelBuilder.Ignore<ErrorGroupRelease>();

            var log = modelBuilder.Entity<ClientEventLog>().Metadata;
            var fingerprint = log.GetIndexes().Single(x => x.Properties.Any(y => string.Equals(y.Name, nameof(ClientEventLog.Fingerprint), StringComparison.Ordinal)));
            log.RemoveIndex(fingerprint);
            modelBuilder.Entity<ClientEventLog>().Ignore(x => x.Fingerprint);

            var covering = log.GetIndexes().Single(x => x.Properties.Select(y => y.Name).SequenceEqual([nameof(ClientEventLog.Application), nameof(ClientEventLog.Timestamp), nameof(ClientEventLog.Type)]));
            log.RemoveIndex(covering);
            modelBuilder.Entity<ClientEventLog>().HasIndex(x => new { x.Application, x.Timestamp });
        }
    }
}
