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

    // SqlClient's own text after the SNI layer's provider name: not localised (TdsParser.ProcessSNIError builds
    // "{context} (provider: {name}, error: {sniError} - {text})" from a literal format; only the context and the
    // provider name are resources). The managed SNI's errors that mean the connection was lost or never made:
    // 0 a read returned no bytes (synchronous path), 2 "Connection was terminated" (the same on the asynchronous
    // path), 11 connection timeout, 40 "Could not open a connection to SQL Server".
    private static readonly string[] SniConnectionLost = [", error: 0 - ", ", error: 2 - ", ", error: 11 - ", ", error: 40 - "];

    // SqlException carries no SQLSTATE, so Warp's generic rules cannot tell "could not connect" from "the server
    // refused the statement": decided here by error number. Connection-level failures (-2 timeout, -1/2/53/40/121
    // network, 233/10053/10054/10060/10061/11001 transport, 4060 database not available yet), Azure SQL's "not
    // currently available" family, a connect that timed out or a session the server ended (IsEndedConnection), and
    // the managed SNI's lost connection (IsLostConnection). Login failures (18456), permission errors (229) and
    // constraint violations (2627) are class 14 and deliberately absent.
    //
    // 26 and 35 are the managed SNI's error numbers ("error locating server/instance", "an internal exception was
    // caught"), but SqlException.Number carries the OS error, not the SNI number (a 35 form reads Number 0 or 10022),
    // so they match only by coincidence: a 35 form is retried for the SocketException or IOException below it
    // (WarpStartupGate.IsUnreachableByDefault). Kept, since removing them changes nothing that was measured.
    //
    // Not "every class 20 and above": SqlClient reports a TLS certificate it does not trust as class 20 (Encrypt=Mandatory:
    // number -2146893019 around an AuthenticationException; Encrypt=Strict: number 0 around an IOException, no SNI
    // part), and so are an unsupported encryption setting, routing and failover errors, and RAISERROR at severity 20.
    // Those repeat; read as "unreachable", the startup gate would wait for them for good after one Warning.
    public bool IsConnectionFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
            {
                return sql.Number is -2 or -1 or 2 or 26 or 35 or 40 or 53 or 121 or 233 or 4060 or 10053 or 10054 or 10060 or 10061 or 11001
                        or 40143 or 40197 or 40501 or 40613 or 42108 or 42109
                    || IsEndedConnection(sql)
                    || IsLostConnection(sql);
            }
        }

        return false;
    }

    // 258: the managed SNI's TCP connect ran past the connect timeout (a host that does not answer, as a restarting
    // container's port can be; Win32Exception "The connection attempt timed out" below, no SocketException). 596: the
    // server ended the session ("Cannot continue the execution because the session is in the kill state", class 21:
    // KILL, or a server going down). Both fatal (class 20 and above); a server message 258 is class 15.
    private static bool IsEndedConnection(SqlException sql) =>
        sql is { Number: 258 or 596, Class: >= 20 };

    // The managed SNI (Linux, macOS) lost the connection with no OS error and no exception to report: number 0
    // (the OS's last error), class 20, nothing below, and one of SniConnectionLost. A SQL Server that is restarting
    // closes a connection during its pre-login handshake ("A connection was successfully established with the
    // server, but then an error occurred during the pre-login handshake. (provider: TCP Provider, error: 0 -
    // Success)"), and one with a statement in flight ("A transport-level error has occurred when receiving results
    // from the server. (provider: TCP Provider, error: 2 - Connection was terminated)" on the asynchronous path,
    // error 0 on the synchronous one). Not any SNI error: the managed SNI reports configuration errors in the same
    // shape (25 invalid connection string, 49 MultiSubnetFailover without TCP, the LocalDB errors). SqlClient's own
    // number-0 errors (routing, failover, unsupported feature, a TLS failure under Encrypt=Strict) carry no SNI part.
    private static bool IsLostConnection(SqlException sql) =>
        sql is { Number: 0, Class: >= 20, InnerException: null }
        && SniConnectionLost.Any(x => sql.Message.Contains(x, StringComparison.Ordinal));
}
