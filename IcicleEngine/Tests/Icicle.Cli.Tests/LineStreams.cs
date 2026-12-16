using System.Collections.Concurrent;
using System.Text;

namespace Icicle.Cli.Tests;

// Standard input that waits for each line, like a client's pipe.
internal sealed class LineFeed : TextReader
{
    private readonly System.Threading.Channels.Channel<string> _lines = System.Threading.Channels.Channel.CreateUnbounded<string>();

    public void Send(string line) => _lines.Writer.TryWrite(line);

    public void End() => _lines.Writer.TryComplete();

    public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        await _lines.Reader.WaitToReadAsync(cancellationToken) && _lines.Reader.TryRead(out var line) ? line : null;
}

internal sealed class SignalLineWriter : TextWriter
{
    private readonly StringBuilder _current = new();
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly Lock _gate = new();

    public event Action<string>? LineWritten;
    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        string? completed = null;
        lock (_gate)
        {
            if (value == '\n')
            {
                completed = _current.ToString().TrimEnd('\r');
                _current.Clear();
                _lines.Enqueue(completed);
            }
            else
            {
                _current.Append(value);
            }
        }
        if (completed is not null) LineWritten?.Invoke(completed);
    }

    public override void Write(string? value)
    {
        if (value is null) return;
        foreach (var ch in value) Write(ch);
    }

    public override void WriteLine(string? value)
    {
        Write(value);
        Write('\n');
    }

    public string Dump() => string.Join('\n', _lines);
}
