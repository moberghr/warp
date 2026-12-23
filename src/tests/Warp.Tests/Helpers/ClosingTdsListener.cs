using System.Net;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Warp.Tests.Helpers;

// Loopback listeners that make SqlClient fail the way a SQL Server that is restarting does, with no database. The
// first accepts, reads the client's first packet (the pre-login) and closes the connection cleanly, and SqlClient
// throws SNI error 0, number 0, class 20, with nothing below it (managed SNI). The second never completes the TCP
// connect, as a host that does not answer (its accept queue is full, so the kernel drops the SYN), and SqlClient
// throws number 258, class 20, with a Win32Exception below.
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

    // A listener whose accept queue is full and never drained: one filler connection fills a backlog of 1 on macOS
    // (Linux takes backlog + 1, hence a second); a connect started after them is not answered until its timeout.
    public static async Task<SqlException> OpenAgainstAFullBacklogAsync()
    {
        using var listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        var fillers = new List<Socket>
        {
            new(SocketType.Stream, ProtocolType.Tcp),
            new(SocketType.Stream, ProtocolType.Tcp),
            new(SocketType.Stream, ProtocolType.Tcp),
        };
        var connecting = fillers.ConvertAll(x => x.ConnectAsync(IPAddress.Loopback, port));
        try
        {
            await connecting[0];
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = $"tcp:127.0.0.1,{port}",
                UserID = "warp",
                Password = "not-used",
                Encrypt = SqlConnectionEncryptOption.Optional,
                ConnectTimeout = 2,
                ConnectRetryCount = 0,
                Pooling = false,
            };
            await using var connection = new SqlConnection(builder.ConnectionString);

            return await Should.ThrowAsync<SqlException>(() => connection.OpenAsync(Xunit.TestContext.Current.CancellationToken));
        }
        finally
        {
            foreach (var filler in fillers)
            {
                filler.Dispose();
            }

            await Task.WhenAll(connecting.Select(async x =>
            {
                try
                {
                    await x;
                }
                catch (SocketException)
                {
                    // A filler the queue never took.
                }
                catch (ObjectDisposedException)
                {
                    // Same, closed before its connect ended.
                }
            }));
        }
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
