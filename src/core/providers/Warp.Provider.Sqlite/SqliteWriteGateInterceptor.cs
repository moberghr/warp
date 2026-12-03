using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Warp.Provider.Sqlite;

/// <summary>
/// Puts Warp's own contexts (<c>WarpServerContext</c>, <c>WarpContext</c>) behind <see cref="SqliteWriteGate"/>: a
/// transaction takes the gate before it begins, and an auto-commit write (a single-statement save, the claim's
/// <c>UPDATE ... RETURNING</c>, the keep-alive) takes it before it runs. Reads never do. Added by
/// <see cref="SqliteServerContextConfigurator{TContext}"/>; the application's context is not gated.
/// <para>
/// The gate is released when the transaction commits, rolls back or fails, when the command completes or fails (a
/// reader's when it is closed or disposed), and, as a backstop, when the connection closes or is disposed: a gate left
/// held would stop every Warp write in the process. Releasing is a no-op for a connection that does not hold it.
/// </para>
/// </summary>
internal sealed class SqliteWriteGateInterceptor : DbCommandInterceptor, IDbTransactionInterceptor, IDbConnectionInterceptor
{
    public static readonly SqliteWriteGateInterceptor Instance = new();

    // The commands that took the gate themselves (auto-commit writes), so only their end releases it: a command inside
    // a transaction, or on a connection that already held the gate, leaves it to its holder.
    private static readonly ConcurrentDictionary<DbCommand, SqliteWriteGate> Owners = new(ReferenceEqualityComparer.Instance);

    private SqliteWriteGateInterceptor()
    {
    }

    // The interceptor begins the transaction itself once it holds the gate (SuppressWithResult), so a BEGIN that fails
    // (the database locked by another process past the timeout) gives the gate back at once: EF raises no transaction
    // event for a failed begin. A connection that already held the gate (RunUnderTransactionLockAsync) lets EF begin.
    public InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        var gate = SqliteWriteGate.For(connection.ConnectionString);
        if (gate is null || !gate.Acquire(connection, TransactionTimeout(connection)))
        {
            return result;
        }

        try
        {
            return InterceptionResult<DbTransaction>.SuppressWithResult(connection.BeginTransaction(eventData.IsolationLevel));
        }
        catch
        {
            gate.Release(connection);
            throw;
        }
    }

    public async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        var gate = SqliteWriteGate.For(connection.ConnectionString);
        if (gate is null || !await gate.AcquireAsync(connection, TransactionTimeout(connection), cancellationToken))
        {
            return result;
        }

        try
        {
            return InterceptionResult<DbTransaction>.SuppressWithResult(await connection.BeginTransactionAsync(eventData.IsolationLevel, cancellationToken));
        }
        catch
        {
            gate.Release(connection);
            throw;
        }
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => ReleaseFor(eventData.Context);

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
        Released(eventData.Context);

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => ReleaseFor(eventData.Context);

    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
        Released(eventData.Context);

    // A BEGIN, COMMIT or ROLLBACK that failed.
    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) => ReleaseFor(eventData.Context);

    public Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default) =>
        Released(eventData.Context);

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Enter(command);

        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await EnterAsync(command, cancellationToken);

        return result;
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Enter(command);

        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await EnterAsync(command, cancellationToken);

        return result;
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Enter(command);

        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        await EnterAsync(command, cancellationToken);

        return result;
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Exit(command);

        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Exit(command);

        return ValueTask.FromResult(result);
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        Exit(command);

        return result;
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        Exit(command);

        return ValueTask.FromResult(result);
    }

    // A reader's statement ends when the reader does (RETURNING rows are still being read until then).
    public override InterceptionResult DataReaderClosing(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        Exit(command);

        return result;
    }

    public override ValueTask<InterceptionResult> DataReaderClosingAsync(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        Exit(command);

        return ValueTask.FromResult(result);
    }

    public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        Exit(command);

        return result;
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData) => Exit(command);

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Exit(command);

        return Task.CompletedTask;
    }

    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData) => Exit(command);

    public override Task CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Exit(command);

        return Task.CompletedTask;
    }

    // Backstop: a connection that ends holding the gate (a transaction disposed without commit or rollback, a
    // pooled context reset) gives it back.
    public InterceptionResult ConnectionClosing(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        ReleaseAll(connection);

        return result;
    }

    public ValueTask<InterceptionResult> ConnectionClosingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        ReleaseAll(connection);

        return ValueTask.FromResult(result);
    }

    public InterceptionResult ConnectionDisposing(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
        ConnectionClosing(connection, eventData, result);

    public ValueTask<InterceptionResult> ConnectionDisposingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
        ConnectionClosingAsync(connection, eventData, result);

    // Whether a statement writes: anything that is not a read. EF's queries start with SELECT (after a tag comment,
    // when tagged); the claim, keep-alive and every save start with UPDATE, INSERT or DELETE.
    internal static bool IsWrite(string commandText)
    {
        var text = commandText.AsSpan();
        while (true)
        {
            text = text.TrimStart();
            if (!text.StartsWith("--", StringComparison.Ordinal))
            {
                break;
            }

            var end = text.IndexOf('\n');
            text = end < 0 ? [] : text[(end + 1)..];
        }

        return !(text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("VALUES", StringComparison.OrdinalIgnoreCase)
            || text.IsEmpty);
    }

    private static TimeSpan TransactionTimeout(DbConnection connection) =>
        SqliteWriteGate.Timeout(connection is SqliteConnection sqlite ? sqlite.DefaultTimeout : 30);

    // The gate this command must take, or null: a read, a command inside a transaction, or a database with no file.
    private static SqliteWriteGate? GateFor(DbCommand command)
    {
        if (command.Transaction is not null || command.Connection is null || !IsWrite(command.CommandText))
        {
            return null;
        }

        var gate = SqliteWriteGate.For(command.Connection.ConnectionString);

        return gate is null || gate.IsHeldBy(command.Connection) ? null : gate;
    }

    private static void Enter(DbCommand command)
    {
        if (GateFor(command) is { } gate && gate.Acquire(command.Connection!, SqliteWriteGate.Timeout(command.CommandTimeout)))
        {
            Owners[command] = gate;
        }
    }

    private static async ValueTask EnterAsync(DbCommand command, CancellationToken ct)
    {
        if (GateFor(command) is { } gate && await gate.AcquireAsync(command.Connection!, SqliteWriteGate.Timeout(command.CommandTimeout), ct))
        {
            Owners[command] = gate;
        }
    }

    private static void Exit(DbCommand command)
    {
        if (Owners.TryRemove(command, out var gate) && command.Connection is { } connection)
        {
            gate.Release(connection);
        }
    }

    private static Task Released(DbContext? context)
    {
        ReleaseFor(context);

        return Task.CompletedTask;
    }

    private static void ReleaseFor(DbContext? context)
    {
        if (context?.Database.GetDbConnection() is { } connection)
        {
            SqliteWriteGate.For(connection.ConnectionString)?.Release(connection);
        }
    }

    private static void ReleaseAll(DbConnection connection)
    {
        foreach (var owned in Owners.Where(x => ReferenceEquals(x.Key.Connection, connection)).Select(x => x.Key).ToList())
        {
            Owners.TryRemove(owned, out _);
        }

        SqliteWriteGate.For(connection.ConnectionString)?.Release(connection);
    }
}
