using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>A WebSocket to a server, at a <c>ws</c> or <c>wss</c> address. It works on other threads, so no call waits.</summary>
/// <remarks>The handshake is its own: <see cref="ClientWebSocket"/> would bring all of HTTP into every game for several players.</remarks>
internal sealed class WebSocketConnection : IHostConnection
{
    private const int MostBytes = 1 << 20;
    // The server waits when the game takes nothing, and nothing piles up here.
    private const int MostMessages = 256;

    private readonly CancellationTokenSource _end = new();
    private readonly Channel<byte[]> _in = Channel.CreateBounded<byte[]>(MostMessages);
    private readonly WebSocketMessages _messages = new();
    private volatile ConnectionState _state;

    public WebSocketConnection(Uri address)
    {
        if (address.Scheme is not ("ws" or "wss")) throw new ArgumentException($"\"{address}\" is no address of a WebSocket.", nameof(address));
        _ = RunAsync(address);
    }

    public ConnectionState State => _state == ConnectionState.Closed && _in.Reader.Count > 0 ? ConnectionState.Open : _state;

    public string? Problem { get; private set; }

    public void Send(ReadOnlySpan<byte> message)
    {
        if (_state == ConnectionState.Open) _messages.Send(message);
    }

    public bool TryReceive(out ReadOnlyMemory<byte> message)
    {
        var there = _in.Reader.TryRead(out var bytes);
        message = bytes;
        return there;
    }

    public void Dispose()
    {
        _in.Writer.TryComplete();
        _messages.Close();
        if (_state == ConnectionState.Opening) _end.Cancel();
    }

    private async Task RunAsync(Uri address)
    {
        try
        {
            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(address.IdnHost, address.Port, _end.Token).ConfigureAwait(false);
            Stream stream = tcp.GetStream();
            if (address.Scheme == "wss")
            {
                var tls = new SslStream(stream);
                stream = tls;
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = address.IdnHost }, _end.Token).ConfigureAwait(false);
            }
            await using (stream)
            {
                await AskAsync(stream, address, _end.Token).ConfigureAwait(false);
                using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions());
                _state = ConnectionState.Open;
                await _messages.RunAsync(socket, MostBytes, TakeAsync, _end.Token).ConfigureAwait(false);
            }
        }
        catch (Exception wrong) when (wrong is SocketException or IOException or AuthenticationException or WebSocketException or InvalidDataException or OperationCanceledException)
        {
            Problem = wrong.GetBaseException().Message.TrimEnd('.');
        }
        finally
        {
            _state = ConnectionState.Closed;
        }
    }

    /// <summary>Waits until there is room; when nobody listens any more, the message is dropped.</summary>
    private async ValueTask TakeAsync(byte[] message)
    {
        while (await _in.Writer.WaitToWriteAsync(_end.Token).ConfigureAwait(false) && !_in.Writer.TryWrite(message)) { }
    }

    private static async Task AskAsync(Stream stream, Uri address, CancellationToken cancel)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET {address.PathAndQuery} HTTP/1.1\r\nHost: {(address.HostNameType == UriHostNameType.IPv6 ? address.Host : address.IdnHost)}:{address.Port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\n\r\n"), cancel).ConfigureAwait(false);
        var answer = await WebSocketHandshake.ReadHeadAsync(stream, cancel).ConfigureAwait(false);
        if (answer is null || !answer.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) || answer.Length < 12)
            throw new IOException("it does not speak HTTP");
        if (!answer.AsSpan(9).StartsWith("101") || WebSocketHandshake.Header(answer, "Sec-WebSocket-Accept") != WebSocketHandshake.AnswerTo(key))
            throw new IOException($"it answered with the HTTP status {(int.TryParse(answer.AsSpan(9, 3), out var status) ? status : 0)}, and a relay answers with 101");
    }
}
