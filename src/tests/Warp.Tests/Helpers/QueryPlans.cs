using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Helpers;

/// <summary>
/// Records the statements a service sends and reads their plans with their own parameters, on every test database:
/// SQL Server's actual plan (STATISTICS XML, so the statement runs), PostgreSQL's EXPLAIN (FORMAT JSON), SQLite's
/// EXPLAIN QUERY PLAN (one detail per line).
/// </summary>
internal static class QueryPlans
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    /// <summary>Runs <paramref name="act"/> on a context of the fixture's database that records every query it sends.</summary>
    public static async Task<StatementRecorder> ObserveAsync(IDatabaseFixture fixture, Func<TestContext, Task> act)
    {
        var recorder = new StatementRecorder();
        var options = (DbContextOptions<TestContext>)fixture.CreateContext().GetService<IDbContextOptions>();
        await using var ctx = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(recorder).Options);

        await act(ctx);

        return recorder;
    }

    /// <summary>
    /// The statement's plan. On PostgreSQL a sequential scan can be priced out (enable_seqscan off), so a test's few rows
    /// show whether an index CAN serve the read.
    /// </summary>
    public static async Task<(string Plan, PlanProvider Provider)> PlanAsync(IDatabaseFixture fixture, RecordedStatement statement, bool withoutSequentialScan = false)
    {
        await using var ctx = fixture.CreateContext();
        var connection = ctx.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(Ct);
        }

        if (ctx.Database.IsSqlServer())
        {
            await ExecuteAsync(connection, "SET STATISTICS XML ON");

            // The rows come first, then the plan as a result set of its own.
            var xml = new System.Text.StringBuilder();
            await using (var command = CommandFor(connection, statement, statement.Sql))
            await using (var plans = await command.ExecuteReaderAsync(Ct))
            {
                do
                {
                    var isPlan = plans.FieldCount == 1 && plans.GetName(0).Contains("Showplan", StringComparison.Ordinal);
                    while (isPlan && await plans.ReadAsync(Ct))
                    {
                        xml.Append(plans.GetString(0));
                    }
                }
                while (await plans.NextResultAsync(Ct));
            }

            await ExecuteAsync(connection, "SET STATISTICS XML OFF");

            return (xml.ToString(), PlanProvider.SqlServer);
        }

        if (ctx.Database.IsNpgsql())
        {
            await ExecuteAsync(connection, withoutSequentialScan ? "SET enable_seqscan = off" : "RESET enable_seqscan");
            await using var command = CommandFor(connection, statement, "EXPLAIN (FORMAT JSON) " + statement.Sql);
            var json = (string)(await command.ExecuteScalarAsync(Ct))!;
            await ExecuteAsync(connection, "RESET enable_seqscan");

            return (json, PlanProvider.PostgreSql);
        }

        await using var explain = CommandFor(connection, statement, "EXPLAIN QUERY PLAN " + statement.Sql);
        await using var reader = await explain.ExecuteReaderAsync(Ct);
        var details = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            details.Add(reader.GetString(reader.GetOrdinal("detail")));
        }

        return (string.Join('\n', details), PlanProvider.Sqlite);
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static DbCommand CommandFor(DbConnection connection, RecordedStatement statement, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var captured in statement.Captured)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = captured.Name;
            parameter.Value = captured.Value ?? DBNull.Value;
            parameter.DbType = captured.DbType;
            command.Parameters.Add(parameter);
        }

        return command;
    }
}

internal enum PlanProvider
{
    SqlServer = 1,
    PostgreSql = 2,
    Sqlite = 3,
}

internal sealed record RecordedStatement(string Sql, List<object?> Parameters, List<CapturedParameter> Captured);

internal sealed record CapturedParameter(string Name, object? Value, System.Data.DbType DbType);

internal sealed class StatementRecorder : DbCommandInterceptor
{
    private readonly List<RecordedStatement> _statements = [];

    public List<RecordedStatement> Statements
    {
        get
        {
            lock (_statements)
            {
                return [.. _statements];
            }
        }
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);

        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Record(command);

        return ValueTask.FromResult(result);
    }

    private void Record(DbCommand command)
    {
        var parameters = command.Parameters
            .Cast<DbParameter>()
            .Select(x => x.Value)
            .ToList();

        var captured = command.Parameters
            .Cast<DbParameter>()
            .Select(x => new CapturedParameter(x.ParameterName, x.Value, x.DbType))
            .ToList();

        lock (_statements)
        {
            _statements.Add(new RecordedStatement(command.CommandText, parameters, captured));
        }
    }
}
