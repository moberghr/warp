using System.Net;
using System.Net.Sockets;

namespace Warp.Tests.Helpers;

// A TCP relay on the loopback in front of a real database. Once armed, the first bytes the client sends (its next
// statement) complete StatementSent; CloseClientSide then closes the client's connection cleanly (FIN), as a server
// that goes down with a statement in flight does. Database-agnostic: it forwards bytes and reads none of them.
internal sealed class StatementCuttingRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly TaskCompletionSource<Socket> _client = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _statementSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Socket _server = new(SocketType.Stream, ProtocolType.Tcp);
    private readonly Task _relaying;
    private int _armed;

    public StatementCuttingRelay(string host, int port)
    {
        _listener.Start();
        _relaying = RelayAsync(host, port);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public Task StatementSent => _statementSent.Task;

    // Called once the connection is open: what the client sends from here on is a statement.
    public void Arm() => Volatile.Write(ref _armed, 1);

    public async Task CloseClientSideAsync()
    {
        var client = await _client.Task;
        client.Shutdown(SocketShutdown.Both);
        client.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        if (_client.Task.IsCompletedSuccessfully)
        {
            (await _client.Task).Dispose();
        }

        _server.Dispose();
        await _relaying;
    }

    private static async Task PumpAsync(Socket from, Socket to, Action? onData)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await from.ReceiveAsync(buffer, SocketFlags.None);
                if (read == 0)
                {
                    return;
                }

                var sent = 0;
                while (sent < read)
                {
                    sent += await to.SendAsync(buffer.AsMemory(sent, read - sent), SocketFlags.None);
                }

                onData?.Invoke();
            }
        }
        catch (SocketException)
        {
            // One side went away: the relay is done.
        }
        catch (ObjectDisposedException)
        {
            // Closed by CloseClientSideAsync or DisposeAsync.
        }
    }

    private async Task RelayAsync(string host, int port)
    {
        Socket client;
        try
        {
            client = await _listener.AcceptSocketAsync();
        }
        catch (SocketException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _client.TrySetResult(client);
        await _server.ConnectAsync(host, port);
        await Task.WhenAll(
            PumpAsync(client, _server, () =>
            {
                if (Volatile.Read(ref _armed) == 1)
                {
                    _statementSent.TrySetResult();
                }
            }),
            PumpAsync(_server, client, null));
    }
}
