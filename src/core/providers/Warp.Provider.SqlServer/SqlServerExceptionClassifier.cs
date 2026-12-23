using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Warp.Core.Data;

namespace Warp.Provider.SqlServer;

internal sealed class SqlServerExceptionClassifier : IDatabaseExceptionClassifier
{
    // SQL Server error numbers 2627 (unique key violation) and 2601 (duplicate key in unique
    // index) both mean "row already exists". Any other DbUpdateException surfaces.
    public bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        return ex.InnerException is SqlException { Number: 2627 or 2601 };
    }

    public bool IsTransientDeadlock(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqlException { Number: 1205 })
            {
                return true;
            }
        }

        return false;
    }

    // SqlClient's own text after the SNI layer's provider name, for SNI error 0: not localised (TdsParser.ProcessSNIError
    // builds "{context} (provider: {name}, error: {sniError} - {text})" from a literal format; only the context and the
    // provider name are resources).
    private const string SniErrorZero = ", error: 0 - ";

    // SqlException carries no SQLSTATE, so Warp's generic rules cannot tell "could not connect" from "the server
    // refused the statement": decided here by error number. Connection-level failures (-2 timeout, -1/2/53/40/121
    // network, 233/10053/10054/10060/10061/11001 transport, 4060 database not available yet), the managed SNI's
    // connect-phase errors (Linux and macOS: 35 "an internal exception was caught" around the socket failure, 26
    // "error locating server/instance"), the server closing the connection (IsClosedByTheServer), and Azure SQL's
    // "not currently available" family. Login failures (18456) and permission errors are deliberately absent.
    public bool IsConnectionFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
            {
                return sql.Number is -2 or -1 or 2 or 26 or 35 or 40 or 53 or 121 or 233 or 4060 or 10053 or 10054 or 10060 or 10061 or 11001
                        or 40143 or 40197 or 40501 or 40613 or 42108 or 42109
                    || IsClosedByTheServer(sql);
            }
        }

        return false;
    }

    // The managed SNI (Linux, macOS) read zero bytes: the server closed the connection, as a restarting SQL Server does
    // between accepting a connection and answering its pre-login packet. SqlClient reports it as SNI error 0 with the
    // OS's last error (0, "Success" / "Undefined error: 0"), class 20, and no exception below ("A connection was
    // successfully established with the server, but then an error occurred during the pre-login handshake.
    // (provider: TCP Provider, error: 0 - Success)"; the same mid-statement reads "A transport-level error has
    // occurred"). Kept narrow: SqlClient's own number-0 class-20 errors (routing, failover, unsupported feature) carry
    // no SNI part; a TLS failure on the managed SNI carries the AuthenticationException below, and on Windows' native
    // SNI a non-zero number.
    private static bool IsClosedByTheServer(SqlException sql) =>
        sql is { Number: 0, Class: >= 20, InnerException: null }
        && sql.Message.Contains(SniErrorZero, StringComparison.Ordinal);
}
