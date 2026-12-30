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

    public EngineLog(Func<uint> frame, int capacity = Capacity)
    {
        ArgumentNullException.ThrowIfNull(frame);
        _frame = frame;
        _feed = new RingFeed<LogRecord>(capacity);
    }

    public long Start => _feed.Start;
    public long End => _feed.End;

    public void Write(LogLevel level, string source, string message, JsonNode? data = null) =>
        _feed.Push(new LogRecord(_frame(), level, source, message, data));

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
