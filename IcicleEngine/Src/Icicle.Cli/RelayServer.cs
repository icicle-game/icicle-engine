using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Icicle.Host.Native;
using Icicle.Net;

namespace Icicle.Cli;

/// <summary>
/// A <see cref="Relay"/> that players reach over WebSocket. It may be open to everyone, so a connection has little time and room, reads
/// nothing here, and can end only itself.
/// </summary>
internal sealed class RelayServer : IAsyncDisposable
{
    // Somewhat more than the relay takes, for those who are about to say who they are and those who are leaving.
    private const int MostConnections = 1200;
    // A player sends 6 KB in a second. At once it is the first message, or what waited in a line that stood still.
    private const double BytesPerSecond = 16 << 10;
    private const double MostBytesAtOnce = Relay.MostBytes + (32 << 10);
    private static readonly TimeSpan AsksWithin = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly TcpListener _listener;
    private readonly Relay _relay;
    private readonly Action<string> _say;
    private int _connections;

    /// <param name="port">0 takes a free one.</param>
    /// <param name="say">Gets a line for each fault of the relay itself.</param>
    public RelayServer(IPAddress address, int port, Action<string> say)
    {
        var began = Stopwatch.GetTimestamp();
        (_relay, _say) = (new(() => Stopwatch.GetElapsedTime(began).TotalSeconds), say);
        _listener = new(address, port);
        _listener.Start();
        Ended = Task.WhenAny(AcceptAsync(), AdvanceAsync()).Unwrap();
    }

    public IPEndPoint Address => (IPEndPoint)_listener.LocalEndpoint;

    /// <summary>Ends when the relay is disposed, or with the fault that stopped it.</summary>
    public Task Ended { get; }

    /// <summary>How many games are played, and how many are connected.</summary>
    public (int Rooms, int Guests) Count
    {
        get { lock (_gate) return (_relay.Rooms, _relay.Guests); }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Dispose();
        await Ended.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task AdvanceAsync()
    {
        using var often = new PeriodicTimer(TimeSpan.FromMilliseconds(2));
        while (await often.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
        {
            lock (_gate) _relay.Advance();
        }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                if (Volatile.Read(ref _connections) < MostConnections) _ = ServeAsync(client);
                else client.Dispose();
            }
            catch (SocketException wrong)
            {
                // Such as no room for another connection in this process: that passes.
                _say($"A connection could not be taken in: {wrong.Message}");
                await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        Interlocked.Increment(ref _connections);
        // One that has much to read keeps nobody else from being taken in.
        await Task.Yield();
        try
        {
            using (client)
            {
                client.NoDelay = true;
                var stream = new Incoming(client.Client);
                if (!await AnswerAsync(stream).ConfigureAwait(false)) return;
                using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
                var messages = new WebSocketMessages();
                Relay.Guest? guest;
                lock (_gate) guest = _relay.Enter(new Line(messages));
                if (guest is null) return;
                try
                {
                    await messages.RunAsync(socket, Relay.MostBytes, message =>
                    {
                        lock (_gate) _relay.Receive(guest, message);
                        return default;
                    }, _stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate) _relay.Leave(guest);
                }
            }
        }
        catch (Exception wrong) when (wrong is IOException or SocketException or WebSocketException or InvalidDataException or OperationCanceledException)
        {
            // The other has done it, and notices by the end of the connection.
        }
        catch (Exception wrong)
        {
            _say($"The relay has a fault: {wrong}");
        }
        finally
        {
            Interlocked.Decrement(ref _connections);
        }
    }

    /// <summary>Begins the WebSocket, whatever path was asked for; false for one that wants something else.</summary>
    private async Task<bool> AnswerAsync(NetworkStream stream)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        late.CancelAfter(AsksWithin);
        if (await WebSocketHandshake.ReadHeadAsync(stream, late.Token).ConfigureAwait(false) is not { } head) return false;
        var asks = head.StartsWith("GET ", StringComparison.Ordinal) && WebSocketHandshake.Header(head, "Sec-WebSocket-Version") == "13" &&
            "websocket".Equals(WebSocketHandshake.Header(head, "Upgrade"), StringComparison.OrdinalIgnoreCase);
        var key = asks ? WebSocketHandshake.Header(head, "Sec-WebSocket-Key") : null;
        const string Else = "This is the relay of a game for several players.\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(key is null
            ? $"HTTP/1.1 426 Upgrade Required\r\nUpgrade: websocket\r\nConnection: Upgrade, close\r\nContent-Type: text/plain\r\nContent-Length: {Else.Length}\r\n\r\n{Else}"
            : $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {WebSocketHandshake.AnswerTo(key)}\r\n\r\n"), late.Token).ConfigureAwait(false);
        return key is not null;
    }

    /// <summary>What one sends. It ends for one who sends more than a player does, be it what a WebSocket takes by itself, such as pings.</summary>
    private sealed class Incoming(Socket socket) : NetworkStream(socket)
    {
        private readonly byte[] _read = new byte[4 << 10];
        private int _at;
        private int _end;
        private double _allowed = MostBytesAtOnce;
        private long _since = Stopwatch.GetTimestamp();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at == _end)
            {
                (_at, _end) = (0, await base.ReadAsync(_read, cancellationToken).ConfigureAwait(false));
                _allowed = Math.Min(MostBytesAtOnce, _allowed + Stopwatch.GetElapsedTime(_since).TotalSeconds * BytesPerSecond) - _end;
                _since = Stopwatch.GetTimestamp();
                if (_allowed < 0) throw new IOException("it sends more than a player does");
            }
            var count = Math.Min(buffer.Length, _end - _at);
            _read.AsMemory(_at, count).CopyTo(buffer);
            _at += count;
            return count;
        }
    }

    private sealed class Line(WebSocketMessages messages) : IRelayLine
    {
        public int Waiting => messages.Waiting;

        public void Send(ReadOnlySpan<byte> message) => messages.Send(message);

        public void Close() => messages.Close();
    }
}
