using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Icicle.Host.Native;

/// <summary>Whole messages over a WebSocket, both ways at once. What is to be sent waits in a queue, all of which goes out before the end.</summary>
internal sealed class WebSocketMessages
{
    private static readonly TimeSpan ClosesWithin = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _end = new();
    private readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    private int _waiting;

    /// <summary>Bytes that are still to be sent.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Does nothing after <see cref="Close"/>.</summary>
    public void Send(ReadOnlySpan<byte> message)
    {
        if (_out.Writer.TryWrite(message.ToArray())) Interlocked.Add(ref _waiting, message.Length);
    }

    /// <summary>Ends the connection once everything is sent, or after a few seconds when the other takes it too slowly.</summary>
    public void Close()
    {
        if (_out.Writer.TryComplete()) _end.CancelAfter(ClosesWithin);
    }

    /// <summary>Returns when the connection has ended, and throws when it broke or brought a message of more than <paramref name="mostBytes"/>.</summary>
    /// <param name="receive">Gets each message; the next one waits for it.</param>
    public async Task RunAsync(WebSocket socket, int mostBytes, Func<byte[], ValueTask> receive, CancellationToken cancel)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancel, _end.Token);
        var end = either.Token;
        var sending = SendAllAsync(socket, end);
        try
        {
            var buffer = new byte[1024];
            for (var length = 0; ;)
            {
                var got = await socket.ReceiveAsync(buffer.AsMemory(length), end).ConfigureAwait(false);
                if (got.MessageType == WebSocketMessageType.Close) return;
                length += got.Count;
                if (length > mostBytes) throw new InvalidDataException("a message is too long");
                if (got.EndOfMessage)
                {
                    await receive(buffer[..length]).ConfigureAwait(false);
                    length = 0;
                }
                else if (length == buffer.Length)
                {
                    Array.Resize(ref buffer, buffer.Length * 2);
                }
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // This side has said goodbye, and the other did not answer in time.
        }
        finally
        {
            Close();
            await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task SendAllAsync(WebSocket socket, CancellationToken end)
    {
        await foreach (var message in _out.Reader.ReadAllAsync(end).ConfigureAwait(false))
        {
            await socket.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, end).ConfigureAwait(false);
            Interlocked.Add(ref _waiting, -message.Length);
        }
        // To shut the socket at once could take from the other what it has not read yet, so the other does.
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, end).ConfigureAwait(false);
    }
}

/// <summary>What both sides say before a stream becomes a WebSocket.</summary>
internal static class WebSocketHandshake
{
    private const int MostBytes = 8 << 10;

    /// <summary>Reads to the empty line that ends the head, and no byte further: that is the WebSocket's. Null when the head is too long or cut off.</summary>
    public static async Task<string?> ReadHeadAsync(Stream stream, CancellationToken cancel)
    {
        var head = new byte[MostBytes];
        for (var length = 1; length <= head.Length && await stream.ReadAsync(head.AsMemory(length - 1, 1), cancel).ConfigureAwait(false) == 1; length++)
        {
            if (head.AsSpan(0, length).EndsWith("\r\n\r\n"u8)) return Encoding.ASCII.GetString(head, 0, length);
        }
        return null;
    }

    public static string? Header(string head, string name) => head.Split("\r\n").Skip(1)
        .Where(line => line.StartsWith(name, StringComparison.OrdinalIgnoreCase) && line.AsSpan(name.Length).StartsWith(":"))
        .Select(line => line[(name.Length + 1)..].Trim()).FirstOrDefault();

    /// <summary>What a server has to answer to the key of the one who asks.</summary>
    public static string AnswerTo(string key) => Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
}
