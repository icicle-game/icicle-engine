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
    private string? _echoed;

    /// <param name="echo">Gets every warning and error as well when it is written, and one that repeats itself once.</param>
    public EngineLog(Func<uint> frame, int capacity = Capacity, Action<LogRecord>? echo = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        _frame = frame;
        _feed = new RingFeed<LogRecord>(capacity);
        _echo = echo;
    }

    public long Start => _feed.Start;
    public long End => _feed.End;

    public void Write(LogLevel level, string source, string message, JsonNode? data = null)
    {
        var record = new LogRecord(_frame(), level, source, message, data);
        _feed.Push(record);
        if (_echo is null || level < LogLevel.Warn || Interlocked.Exchange(ref _echoed, message) == message) return;
        _echo(record);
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
