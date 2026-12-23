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

    /// <summary>
    /// Both directions forwarded until a connection sends a statement containing the marker (<see cref="Relay.SetMarker"/>);
    /// from then on what the database answers on that connection is discarded, after the number of whole SQL Server
    /// replies the marker lets through (the statement's own, when its COMMIT is the next round trip), or from the first
    /// later send that contains a second text (a PostgreSQL COMMIT, which is a statement of its own after the marked
    /// one). Other connections pass.
    /// </summary>
    DropRepliesAfterMarker = 5,
}

/// <summary>
/// A TCP relay between one worker process and the database. It does not parse the wire protocol, so it can cut,
/// half-drop or refuse a process's connections at the moment the controller decides, without touching the
/// database or any other process; to aim at one statement it only looks for a marker in the bytes a connection
/// sends (as ASCII and as UTF-16, the statement text on PostgreSQL and on SQL Server). One relay per process
/// under test.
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
    private long _marked;
    private byte[][] _markers = [];
    private byte[][] _dropFrom = [];
    private int _passReplies;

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

    /// <summary>Connections that sent the marker while <see cref="RelayMode.DropRepliesAfterMarker"/> was on.</summary>
    public long MarkedConnections => Interlocked.Read(ref _marked);

    /// <summary>
    /// The statement text <see cref="RelayMode.DropRepliesAfterMarker"/> looks for, and when a marked connection's
    /// answers start being discarded: after <paramref name="passTdsReplies"/> whole SQL Server (TDS) replies, or, with
    /// <paramref name="dropFrom"/>, from the first later send on it that contains that text (its answers included).
    /// </summary>
    public void SetMarker(string marker, int passTdsReplies = 0, string? dropFrom = null)
    {
        if (passTdsReplies > 0 && dropFrom is not null)
        {
            throw new ArgumentException("Pass TDS replies or drop from a later text, not both.", nameof(dropFrom));
        }

        _passReplies = passTdsReplies;
        _dropFrom = dropFrom is null ? [] : Encodings(dropFrom);
        _markers = Encodings(marker);
    }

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
            var marked = new MarkedConnection();
            await Task.WhenAny(
                PumpAsync(client, database, RelayMode.DropToDatabase, toDatabase: true, marked),
                PumpAsync(database, client, RelayMode.DropToClient, toDatabase: false, marked));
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

    private async Task PumpAsync(TcpClient from, TcpClient to, RelayMode drops, bool toDatabase, MarkedConnection marked)
    {
        var buffer = new byte[16 * 1024];
        var seen = new List<byte>();
        var seenAfterMark = new List<byte>();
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

                if (mode == drops || (mode == RelayMode.DropRepliesAfterMarker && !toDatabase && marked.Dropping))
                {
                    Interlocked.Add(ref toDatabase ? ref _droppedToDatabase : ref _droppedToClient, read);

                    continue;
                }

                if (mode == RelayMode.DropRepliesAfterMarker && !toDatabase && marked.PassingReplies)
                {
                    // The replies let through end inside this read: the rest of it is the first discarded answer.
                    var forward = marked.Pass(buffer.AsSpan(0, read));
                    await target.WriteAsync(buffer.AsMemory(0, forward), _stop.Token);
                    Interlocked.Add(ref _droppedToClient, read - forward);

                    continue;
                }

                // Marked before the bytes go on, so every answer to them is discarded. A marker split across two
                // reads is found by keeping the end of the previous one.
                if (mode == RelayMode.DropRepliesAfterMarker && toDatabase && marked.WaitingForDropFrom && Contains(seenAfterMark, buffer.AsSpan(0, read), _dropFrom))
                {
                    marked.StartDropping();
                }
                else if (mode == RelayMode.DropRepliesAfterMarker && toDatabase && !marked.IsMarked && Contains(seen, buffer.AsSpan(0, read), _markers))
                {
                    marked.Mark(_passReplies, waitForDropFrom: _dropFrom.Length > 0);
                    Interlocked.Increment(ref _marked);
                }

                await target.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // The connection was reset, by either side or by the relay.
        }
    }

    private static byte[][] Encodings(string text) => [System.Text.Encoding.ASCII.GetBytes(text), System.Text.Encoding.Unicode.GetBytes(text)];

    private static bool Contains(List<byte> seen, ReadOnlySpan<byte> read, byte[][] markers)
    {
        if (markers.Length == 0)
        {
            return false;
        }

        seen.AddRange(read);
        var keep = markers.Max(x => x.Length) - 1;
        var found = markers.Any(x => seen.ToArray().AsSpan().IndexOf(x) >= 0);
        if (seen.Count > keep)
        {
            seen.RemoveRange(0, seen.Count - keep);
        }

        return found;
    }

    // A connection the marker was seen on. Replies are counted by TDS packets: an 8-byte header whose status bit 0
    // ends a message and whose bytes 2-3 are the packet's length, big-endian. Nothing else of the protocol is read.
    private sealed class MarkedConnection
    {
        private readonly byte[] _header = new byte[8];
        private volatile bool _dropping;
        private volatile bool _marked;
        private volatile bool _waitingForDropFrom;
        private volatile int _repliesToPass;
        private int _headerRead;
        private int _remaining;
        private bool _endsMessage;

        public bool Dropping => _dropping;

        public bool IsMarked => _marked;

        public bool WaitingForDropFrom => _waitingForDropFrom;

        public bool PassingReplies => _repliesToPass > 0;

        public void Mark(int passReplies, bool waitForDropFrom)
        {
            _marked = true;
            _waitingForDropFrom = waitForDropFrom;
            _repliesToPass = passReplies;
            _dropping = passReplies == 0 && !waitForDropFrom;
        }

        public void StartDropping()
        {
            _waitingForDropFrom = false;
            _dropping = true;
        }

        // How many of these bytes belong to the replies still to be let through.
        public int Pass(ReadOnlySpan<byte> bytes)
        {
            var i = 0;
            while (i < bytes.Length)
            {
                if (_remaining == 0)
                {
                    _header[_headerRead++] = bytes[i++];
                    if (_headerRead < _header.Length)
                    {
                        continue;
                    }

                    _headerRead = 0;
                    _endsMessage = (_header[1] & 1) == 1;
                    _remaining = ((_header[2] << 8) | _header[3]) - _header.Length;
                }
                else
                {
                    var take = Math.Min(_remaining, bytes.Length - i);
                    _remaining -= take;
                    i += take;
                }

                if (_remaining == 0 && _headerRead == 0 && _endsMessage)
                {
                    _endsMessage = false;
                    _repliesToPass--;
                    if (_repliesToPass == 0)
                    {
                        _dropping = true;

                        return i;
                    }
                }
            }

            return bytes.Length;
        }
    }
}
