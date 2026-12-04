using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Warp.Core.Data;

namespace Warp.Provider.Sqlite;

internal sealed class SqliteExceptionClassifier : IDatabaseExceptionClassifier
{
    // SQLite result codes (https://sqlite.org/rescode.html). The extended codes carry the primary code in their low
    // byte, so the primary code is read from there whichever of the two a SqliteException reports.
    private const int Busy = 5;
    private const int Locked = 6;
    private const int CannotOpen = 14;
    private const int ConstraintPrimaryKey = 1555;
    private const int ConstraintUnique = 2067;

    // A UNIQUE or PRIMARY KEY constraint, and nothing else: a CHECK, NOT NULL or foreign-key failure is also
    // SQLITE_CONSTRAINT (19), and must surface so the operator sees the real defect.
    public bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        return ex.InnerException is SqliteException { SqliteExtendedErrorCode: ConstraintUnique or ConstraintPrimaryKey };
    }

    // SQLite has one writer and no deadlock detection. A connection that finds the database locked retries until its
    // command timeout and then fails with SQLITE_BUSY (or SQLITE_LOCKED, on a shared-cache table): the other writer
    // held the lock for the whole timeout. Another attempt after it commits succeeds, which is what the callers'
    // deadlock retry does.
    public bool IsTransientDeadlock(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite && PrimaryCode(sqlite) is Busy or Locked)
            {
                return true;
            }
        }

        return false;
    }

    // SQLITE_CANTOPEN: the file or its directory is not there (yet), or cannot be opened. Retried by the startup gate
    // with RequireDatabaseAtStartup off, as an unreachable server is on the other providers.
    public bool IsConnectionFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite)
            {
                return PrimaryCode(sqlite) == CannotOpen;
            }
        }

        return false;
    }

    private static int PrimaryCode(SqliteException ex) => ex.SqliteErrorCode & 0xFF;
}
