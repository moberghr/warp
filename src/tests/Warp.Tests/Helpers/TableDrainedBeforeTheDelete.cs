using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Warp.Tests.Helpers;

// Empties a table right before the first DELETE an EF command sends, as another pass that drained the same rows
// and committed would have. It runs on the command's own connection and transaction: a second connection would wait
// on SQLite's single write lock (and the transaction's row locks elsewhere), while the effect on the delete is the same.
internal sealed class TableDrainedBeforeTheDelete : DbCommandInterceptor
{
    private readonly string _sql;
    private int _done;

    private TableDrainedBeforeTheDelete(string sql) => _sql = sql;

    public static TableDrainedBeforeTheDelete For<TEntity>(DbContext context)
    {
        var entity = context.Model.FindEntityType(typeof(TEntity))!;
        var table = context.GetService<ISqlGenerationHelper>().DelimitIdentifier(entity.GetTableName()!, entity.GetSchema());

        return new TableDrainedBeforeTheDelete("DELETE FROM " + table);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await DrainAsync(command, cancellationToken);

        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await DrainAsync(command, cancellationToken);

        return result;
    }

    private async Task DrainAsync(DbCommand command, CancellationToken ct)
    {
        // Not "starts with": EF 11 on SQL Server sends "SET NOCOUNT OFF; DELETE FROM ...".
        if (!command.CommandText.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) || Interlocked.Exchange(ref _done, 1) == 1)
        {
            return;
        }

        await using var drain = command.Connection!.CreateCommand();
        drain.Transaction = command.Transaction;
        drain.CommandText = _sql;
        await drain.ExecuteNonQueryAsync(ct);
    }
}
