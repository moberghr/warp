using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Warp.Provider.Sqlite;

// Puts Warp's own contexts (WarpContext, every lease of it) behind SqliteWriteGate: a transaction takes the gate before it
// begins, and an auto-commit write (a single-statement save, the claim's UPDATE ... RETURNING, the keep-alive) takes it
// before it runs. Reads never do. Added to Warp's own contexts by SqliteServerContextConfigurator and to the
// application's context through IWarpApplicationContextInterceptors (SqliteApplicationContextInterceptors), so every
// writer to the file in this process queues on one gate. On a context that is not SQLite, or has no file, it does
// nothing.
//
// The gate is released when the transaction commits, rolls back or fails, when the command completes or fails (a
// reader's once it is closed), and, as a backstop, when the connection closes or is disposed: a gate left held would stop
// every Warp write in the process. A transaction disposed without commit or rollback raises no EF event, and a pooled
// context reset closes the connection, so the backstop is what releases those (SqliteServerContextGateTests). Releasing
// is a no-op for a connection that does not hold it.
internal sealed class SqliteWriteGateInterceptor : DbCommandInterceptor, IDbTransactionInterceptor, IDbConnectionInterceptor
{
    public static readonly SqliteWriteGateInterceptor Instance = new();

    // The commands that took the gate themselves (auto-commit writes), so only their end releases it: a command inside
    // a transaction, or on a connection that already held the gate, leaves it to its holder. The connection it was
    // taken for is kept with it: the release must not depend on the command still having one.
    private static readonly ConcurrentDictionary<DbCommand, Taken> Owners = new(ReferenceEqualityComparer.Instance);

    private SqliteWriteGateInterceptor()
    {
    }

    // The interceptor begins the transaction itself once it holds the gate (SuppressWithResult), so a BEGIN that fails
    // (the database locked by another process past the timeout) gives the gate back at once: EF raises no transaction
    // event for a failed begin. A connection that already holds the gate lets EF begin.
    public InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        var gate = GateOf(connection);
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
        var gate = GateOf(connection);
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

    // A reader's statement ends when the reader does: until SQLite resets it, an auto-commit write whose reader was not
    // read to the end still holds the write lock. EF raises these events BEFORE it closes the reader, so a release here
    // would let a waiter on to SQLite's lock while it is still taken (and into the driver's busy wait). For a command
    // that took the gate the interceptor closes the reader itself and releases after that, also when the close throws.
    public override InterceptionResult DataReaderClosing(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        if (!Owners.ContainsKey(command))
        {
            return result;
        }

        try
        {
            eventData.DataReader.Close();
        }
        finally
        {
            Exit(command);
        }

        return InterceptionResult.Suppress();
    }

    public override async ValueTask<InterceptionResult> DataReaderClosingAsync(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        if (!Owners.ContainsKey(command))
        {
            return result;
        }

        try
        {
            await eventData.DataReader.CloseAsync();
        }
        finally
        {
            Exit(command);
        }

        return InterceptionResult.Suppress();
    }

    // EF closes a reader before it disposes it, and the close above already released, so this finds an owner only if a
    // reader is disposed without that close. The reader is disposed here before the release (a second dispose does
    // nothing), and EF's dispose is NOT suppressed: suppressing it would also skip disposing the command and closing
    // the connection.
    public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        if (!Owners.ContainsKey(command))
        {
            return result;
        }

        try
        {
            eventData.DataReader.Dispose();
        }
        finally
        {
            Exit(command);
        }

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

    // Whether a statement writes: anything that is not a read. A query starts with SELECT, or WITH for a common table
    // expression, after any comments (EF's tags, an application's own); the claim, keep-alive and every save start with
    // UPDATE, INSERT or DELETE. A WITH statement writes only when one of its statement keywords does (INSERT, UPDATE,
    // DELETE, REPLACE INTO): on the application's context a read must not queue behind writers.
    internal static bool IsWrite(string commandText)
    {
        var text = SkipComments(commandText.AsSpan());
        if (StartsWithWord(text, "WITH"))
        {
            return HasWriteKeyword(text);
        }

        return !(text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("VALUES", StringComparison.OrdinalIgnoreCase)
            || text.IsEmpty);
    }

    // Leading whitespace and comments: "--" to the end of the line, "/*" to "*/".
    private static ReadOnlySpan<char> SkipComments(ReadOnlySpan<char> text)
    {
        while (true)
        {
            text = text.TrimStart();
            if (text.StartsWith("--", StringComparison.Ordinal))
            {
                var end = text.IndexOf('\n');
                text = end < 0 ? [] : text[(end + 1)..];
            }
            else if (text.StartsWith("/*", StringComparison.Ordinal))
            {
                var end = text[2..].IndexOf("*/", StringComparison.Ordinal);
                text = end < 0 ? [] : text[(end + 4)..];
            }
            else
            {
                return text;
            }
        }
    }

    private static bool StartsWithWord(ReadOnlySpan<char> text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase) && (text.Length == word.Length || !IsWordCharacter(text[word.Length]));

    // A write keyword anywhere outside string literals, quoted identifiers and comments. REPLACE counts only as
    // REPLACE INTO: replace(...) is a function.
    private static bool HasWriteKeyword(ReadOnlySpan<char> text)
    {
        var at = 0;
        while (at < text.Length)
        {
            var rest = text[at..];
            if (rest[0] is '\'' or '"' or '`' or '[')
            {
                var end = rest[1..].IndexOf(rest[0] == '[' ? ']' : rest[0]);
                if (end < 0)
                {
                    return false;
                }

                at += end + 2;
            }
            else if (rest.StartsWith("--", StringComparison.Ordinal) || rest.StartsWith("/*", StringComparison.Ordinal))
            {
                at = text.Length - SkipComments(rest).Length;
            }
            else if (IsWordCharacter(rest[0]))
            {
                var length = 1;
                while (length < rest.Length && IsWordCharacter(rest[length]))
                {
                    length++;
                }

                var word = rest[..length];
                if (word.Equals("INSERT", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("UPDATE", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
                    || (word.Equals("REPLACE", StringComparison.OrdinalIgnoreCase) && StartsWithWord(SkipComments(rest[length..]), "INTO")))
                {
                    return true;
                }

                at += length;
            }
            else
            {
                at++;
            }
        }

        return false;
    }

    private static bool IsWordCharacter(char character) => char.IsLetterOrDigit(character) || character == '_';

    // The gate of the file a connection opens; none for a connection that is not SQLite (an application's context on
    // another provider) or has no file.
    private static SqliteWriteGate? GateOf(DbConnection? connection) =>
        connection is SqliteConnection ? SqliteWriteGate.For(connection.ConnectionString) : null;

    private static TimeSpan TransactionTimeout(DbConnection connection) =>
        SqliteWriteGate.Timeout(connection is SqliteConnection sqlite ? sqlite.DefaultTimeout : 30);

    // The gate this command must take, or null: a read, a command inside a transaction, or a database with no file.
    private static SqliteWriteGate? GateFor(DbCommand command)
    {
        if (command.Transaction is not null || command.Connection is null || !IsWrite(command.CommandText))
        {
            return null;
        }

        var gate = GateOf(command.Connection);

        return gate is null || gate.IsHeldBy(command.Connection) ? null : gate;
    }

    private static void Enter(DbCommand command)
    {
        if (GateFor(command) is { } gate && gate.Acquire(command.Connection!, SqliteWriteGate.Timeout(command.CommandTimeout)))
        {
            Owners[command] = new Taken(gate, command.Connection!);
        }
    }

    private static async ValueTask EnterAsync(DbCommand command, CancellationToken ct)
    {
        if (GateFor(command) is { } gate && await gate.AcquireAsync(command.Connection!, SqliteWriteGate.Timeout(command.CommandTimeout), ct))
        {
            Owners[command] = new Taken(gate, command.Connection!);
        }
    }

    private static void Exit(DbCommand command)
    {
        if (Owners.TryRemove(command, out var taken))
        {
            taken.Gate.Release(taken.Connection);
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
            GateOf(connection)?.Release(connection);
        }
    }

    // Runs on every connection close, so it allocates nothing when no auto-commit write is in flight.
    private static void ReleaseAll(DbConnection connection)
    {
        if (!Owners.IsEmpty)
        {
            var owned = Owners
                .Where(x => ReferenceEquals(x.Value.Connection, connection))
                .Select(x => x.Key)
                .ToList();
            foreach (var command in owned)
            {
                Owners.TryRemove(command, out _);
            }
        }

        GateOf(connection)?.Release(connection);
    }

    private readonly record struct Taken(SqliteWriteGate Gate, DbConnection Connection);
}
