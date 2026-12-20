using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Providers.PostgreSql;

/// <summary>
/// The optional statistic key index of <c>operations/postgresql.md</c>, run as the page prints it: afterwards the status
/// page's prefix read of the statistic table (the dropped-record counts) can use it. The test database's collation is not
/// C, where the primary key cannot serve a LIKE; before the statement that read scans the table.
/// </summary>
[Trait("Category", "PostgreSql")]
public class StatisticKeyPrefixIndexDocsTests : IClassFixture<PostgreSqlClassFixture>
{
    private const string Heading = "-- PostgreSQL: statistic key prefix index";

    private readonly PostgreSqlClassFixture _fixture;

    public StatisticKeyPrefixIndexDocsTests(PostgreSqlClassFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task DocumentedStatement_StatusPagePrefixRead_UsesTheIndex()
    {
        // Arrange: statistic rows under the dropped-record prefix and beside it.
        await _fixture.ResetAsync();
        await using (var seed = _fixture.CreateContext())
        {
            seed.Set<Statistic>().AddRange(
                new Statistic { Key = "warpsys:records-dropped:adapter:h1:2026122009", Value = 3 },
                new Statistic { Key = "warpsys:records-dropped:client:h1:2026122009", Value = 1 },
                new Statistic { Key = "stats:succeeded", Value = 10 });
            await seed.SaveChangesAsync(Ct);
        }

        var read = await StatusPageStatisticPrefixReadAsync();
        (await PlanAsync(read)).ShouldNotContain("ix_statistic_key_prefix", Case.Sensitive, "the index is not there yet");

        // Act: the statement as the page prints it (default schema, snake case naming: the test model's).
        await using (var ctx = _fixture.CreateContext())
        {
            await ctx.Database.ExecuteSqlRawAsync(DocumentedStatement(), Ct);
        }

        // Assert
        (await PlanAsync(read)).ShouldContain("ix_statistic_key_prefix", Case.Sensitive, read.CommandText);
    }

    private static string DocumentedStatement()
    {
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Providers", "PostgreSql", "postgresql.md")).ReplaceLineEndings("\n");
        var start = page.IndexOf(Heading, StringComparison.Ordinal);
        start.ShouldBeGreaterThan(0);
        var statement = page[(start + Heading.Length)..].Split("\n```", 2)[0].Trim();
        statement.ShouldStartWith("CREATE INDEX CONCURRENTLY");

        return statement;
    }

    // The status page's read of the statistic table by key prefix, as it reaches the database.
    private async Task<NpgsqlCommand> StatusPageStatisticPrefixReadAsync()
    {
        var recorder = new CommandRecorder();
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        await using var ctx = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(recorder).Options);

        await new DashboardStatsService<TestContext>(ctx, TimeProvider.System).GetWarpStatus();

        return recorder.Commands.First(x => x.CommandText.Contains("FROM warp.statistic", StringComparison.Ordinal)
            && x.CommandText.Contains("LIKE", StringComparison.Ordinal));
    }

    // EXPLAIN with the read's own parameters, a sequential scan priced out: the plan names an index only if it can serve
    // the read.
    private async Task<string> PlanAsync(NpgsqlCommand read)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection))
        {
            await off.ExecuteNonQueryAsync(Ct);
        }

        await using var explain = new NpgsqlCommand("EXPLAIN (FORMAT JSON) " + read.CommandText, connection);
        foreach (NpgsqlParameter parameter in read.Parameters)
        {
            explain.Parameters.Add(parameter.Clone());
        }

        return (string)(await explain.ExecuteScalarAsync(Ct))!;
    }

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        private readonly List<NpgsqlCommand> _commands = [];

        public List<NpgsqlCommand> Commands
        {
            get
            {
                lock (_commands)
                {
                    return [.. _commands];
                }
            }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var copy = new NpgsqlCommand(command.CommandText);
            foreach (NpgsqlParameter parameter in command.Parameters)
            {
                copy.Parameters.Add(parameter.Clone());
            }

            lock (_commands)
            {
                _commands.Add(copy);
            }

            return ValueTask.FromResult(result);
        }
    }
}
