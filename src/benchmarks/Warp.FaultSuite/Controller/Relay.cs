using System.Net;
using System.Net.Sockets;

namespace Warp.FaultSuite.Controller;

/// <summary>What a relay does with the bytes of the connections it carries.</summary>
public enum RelayMode
{
    /// <summary>Both directions forwarded.</summary>
    Pass = 1,

    /// <summary>Client-to-database bytes are read and discarded: what the process sends never arrives.</summary>
    DropToDatabase = 2,

    /// <summary>Database-to-client bytes are read and discarded: what the database answers never arrives.</summary>
    DropToClient = 3,

    /// <summary>Every open connection is reset and new ones are reset on accept: the database is unreachable.</summary>
    Down = 4,
}

/// <summary>
/// A TCP relay between one worker process and the database. It does not read the wire protocol, so it can cut,
/// half-drop or refuse a process's connections at the moment the controller decides, without touching the
/// database or any other process. One relay per process under test.
/// </summary>
public sealed class Relay : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _sync = new();
    private readonly List<(TcpClient Client, TcpClient Database)> _open = [];
    private readonly Task _accept;
    private long _resets;
    private long _droppedToDatabase;
    private long _droppedToClient;

    public Relay(string targetHost, int targetPort)
    {
        _targetHost = targetHost;
        _targetPort = targetPort;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = AcceptAsync();
    }

    public int Port { get; }

    public RelayMode Mode { get; private set; } = RelayMode.Pass;

    /// <summary>Bytes the relay has discarded on their way to the database since it started.</summary>
    public long DroppedToDatabase => Interlocked.Read(ref _droppedToDatabase);

    /// <summary>Bytes the relay has discarded on their way to the client since it started.</summary>
    public long DroppedToClient => Interlocked.Read(ref _droppedToClient);

    /// <summary>Changes what happens to bytes from now on; <see cref="RelayMode.Down"/> also resets every open connection.</summary>
    public void Set(RelayMode mode)
    {
        Mode = mode;
        if (mode == RelayMode.Down)
        {
            ResetAll();
        }
    }

    /// <summary>Resets every open connection (RST, not a clean close), whatever the mode.</summary>
    public void ResetAll()
    {
        List<(TcpClient Client, TcpClient Database)> open;
        lock (_sync)
        {
            // A connection accepted before this reset and still connecting is refused when it would be admitted.
            _resets++;
            open = [.. _open];
            _open.Clear();
        }

        foreach (var (client, database) in open)
        {
            Reset(client);
            Reset(database);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        ResetAll();
        try
        {
            await _accept;
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }

        _stop.Dispose();
    }

    // A pair can be reset from two places at once (ResetAll, and its own pump ending), and a closed TcpClient has no
    // socket any more, so the socket is read once and a pair that is already closed is left alone.
    private static void Reset(TcpClient client)
    {
        var socket = client.Client;
        if (socket is null)
        {
            return;
        }

        try
        {
            socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Already closed.
        }

        client.Close();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return;
            }

            if (Mode == RelayMode.Down)
            {
                Reset(client);

                continue;
            }

            long resets;
            lock (_sync)
            {
                resets = _resets;
            }

            _ = CarryAsync(client, resets);
        }
    }

    private async Task CarryAsync(TcpClient client, long resetsAtAccept)
    {
        var database = new TcpClient();
        try
        {
            await database.ConnectAsync(_targetHost, _targetPort, _stop.Token);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            Reset(client);
            database.Dispose();

            return;
        }

        client.NoDelay = true;
        database.NoDelay = true;
        bool admitted;
        lock (_sync)
        {
            // A reset since the accept covered this connection too: it must not outlive the cut.
            admitted = _resets == resetsAtAccept && Mode != RelayMode.Down;
            if (admitted)
            {
                _open.Add((client, database));
            }
        }

        if (!admitted)
        {
            Reset(client);
            Reset(database);

            return;
        }

        try
        {
            await Task.WhenAny(
                PumpAsync(client, database, RelayMode.DropToDatabase, toDatabase: true),
                PumpAsync(database, client, RelayMode.DropToClient, toDatabase: false));
        }
        finally
        {
            lock (_sync)
            {
                _open.Remove((client, database));
            }

            Reset(client);
            Reset(database);
        }
    }

    private async Task PumpAsync(TcpClient from, TcpClient to, RelayMode drops, bool toDatabase)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            var source = from.GetStream();
            var target = to.GetStream();
            while (true)
            {
                var read = await source.ReadAsync(buffer, _stop.Token);
                if (read == 0)
                {
                    return;
                }

                var mode = Mode;
                if (mode == RelayMode.Down)
                {
                    return;
                }

                if (mode == drops)
                {
                    Interlocked.Add(ref toDatabase ? ref _droppedToDatabase : ref _droppedToClient, read);

                    continue;
                }

                await target.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // The connection was reset, by either side or by the relay.
        }
    }
}
