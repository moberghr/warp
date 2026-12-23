using System.Net;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Warp.Tests.Helpers;

// A TCP listener that accepts a connection, reads the client's first packet (SqlClient's pre-login) and closes it
// cleanly, as a SQL Server that is restarting can: SqlClient then throws what it throws when the server goes away
// during the pre-login handshake (SNI error 0, number 0, class 20, nothing below it on the managed SNI).
internal sealed class ClosingTdsListener : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Task _accepting;

    private ClosingTdsListener()
    {
        _listener.Start();
        _accepting = AcceptOnceAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    // Opens one connection to a fresh listener and returns the SqlException it threw.
    public static async Task<SqlException> OpenAndCaptureAsync()
    {
        await using var listener = new ClosingTdsListener();
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:127.0.0.1,{listener.Port}",
            UserID = "warp",
            Password = "not-used",
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            ConnectTimeout = 5,
            ConnectRetryCount = 0,
            Pooling = false,
        };
        await using var connection = new SqlConnection(builder.ConnectionString);

        return await Should.ThrowAsync<SqlException>(() => connection.OpenAsync(Xunit.TestContext.Current.CancellationToken));
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        await _accepting;
    }

    private async Task AcceptOnceAsync()
    {
        try
        {
            using var socket = await _listener.AcceptSocketAsync();
            var buffer = new byte[4096];
            await socket.ReceiveAsync(buffer, SocketFlags.None);
            socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
            // The listener was stopped before a client came.
        }
        catch (ObjectDisposedException)
        {
            // Same, on a platform that reports it this way.
        }
    }
}
