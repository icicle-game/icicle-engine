using System.Text.Json.Nodes;

namespace Icicle.Core;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

/// <summary>Structured log record stamped only with simulation frame (no wall-clock time for determinism).</summary>
public sealed record LogRecord(
    uint Frame,
    LogLevel Level,
    string Source,
    string Message,
    JsonNode? Data = null);

/// <summary>Per-System logging facade whose records flush deterministically at Schedule end or failure.</summary>
public abstract class SystemLogger : ISystemParam<SystemLogger>
{
    static SystemParam? ISystemParam<SystemLogger>.Declare() => SystemParam.Log();
    static SystemLogger ISystemParam<SystemLogger>.Bind(SystemContext context, string name) => context.Logger;

    public abstract void Debug(string message, JsonNode? data = null);
    public abstract void Info(string message, JsonNode? data = null);
    public abstract void Warn(string message, JsonNode? data = null);
    public abstract void Error(string message, JsonNode? data = null);
}

/// <summary>Ring-buffered deterministic engine log retaining the newest 20,000 records.</summary>
public sealed class EngineLog
{
    public const int Capacity = 20_000;

    private readonly Func<uint> _frame;
    private readonly RingFeed<LogRecord> _feed;
    private readonly Action<LogRecord>? _echo;

    /// <summary>How long a message has to stay away before it is echoed again.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(5);
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, long> _echoed = new(StringComparer.Ordinal);
    private long _swept;

    /// <param name="echo">Gets every warning and error as well when it is written, but one that keeps coming only once.</param>
    public EngineLog(Func<uint> frame, int capacity = Capacity, Action<LogRecord>? echo = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        _frame = frame;
        _feed = new RingFeed<LogRecord>(capacity);
        _echo = echo;
        _clock = clock ?? TimeProvider.System;
    }

    public long Start => _feed.Start;
    public long End => _feed.End;

    public void Write(LogLevel level, string source, string message, JsonNode? data = null)
    {
        var record = new LogRecord(_frame(), level, source, message, data);
        _feed.Push(record);
        if (_echo is null || level < LogLevel.Warn || KeepsComing(message)) return;
        _echo(record);
    }

    private bool KeepsComing(string message)
    {
        lock (_echoed)
        {
            var now = _clock.GetTimestamp();
            bool Lately(long at) => _clock.GetElapsedTime(at, now) < Quiet;
            if (!Lately(_swept))
            {
                foreach (var (text, at) in _echoed)
                    if (!Lately(at)) _echoed.Remove(text);
                _swept = now;
            }
            var again = _echoed.TryGetValue(message, out var last) && Lately(last);
            _echoed[message] = now;
            return again;
        }
    }

    /// <summary>Prints a record to stderr, which is the console of the page in a browser: in a published Game nothing else shows it.</summary>
    public static void ToConsole(LogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        Console.Error.WriteLine($"[{(record.Level == LogLevel.Error ? "error" : "warning")}] {record.Source}: {record.Message}");
    }

    public FeedReadResult<LogRecord> Read(
        long since = 0,
        LogLevel minLevel = LogLevel.Debug,
        string? source = null,
        int limit = int.MaxValue) =>
        _feed.ReadSince(
            since,
            limit,
            r => r.Level >= minLevel && (source is null || string.Equals(r.Source, source, StringComparison.Ordinal)));

    public void Clear() => _feed.Clear();
}
