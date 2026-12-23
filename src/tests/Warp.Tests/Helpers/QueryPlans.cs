using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Helpers;

/// <summary>Records the statements a service sends, with their parameter values, on every test database.</summary>
internal static class QueryPlans
{
    /// <summary>Runs <paramref name="act"/> on a context of the fixture's database that records every query it sends.</summary>
    public static async Task<StatementRecorder> ObserveAsync(IDatabaseFixture fixture, Func<TestContext, Task> act)
    {
        var recorder = new StatementRecorder();
        var options = (DbContextOptions<TestContext>)fixture.CreateContext().GetService<IDbContextOptions>();
        await using var ctx = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(recorder).Options);

        await act(ctx);

        return recorder;
    }
}

internal sealed record RecordedStatement(string Sql, List<object?> Parameters);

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

        lock (_statements)
        {
            _statements.Add(new RecordedStatement(command.CommandText, parameters));
        }
    }
}
