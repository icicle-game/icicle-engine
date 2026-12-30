namespace Icicle.Core;

/// <summary>The color of a line on the screen: red, green and blue from 0 to 1.</summary>
public readonly record struct ScreenColor(float R, float G, float B)
{
    public static ScreenColor White => new(1f, 1f, 1f);
}

/// <summary>One <see cref="ScreenPrinter.Print"/>, kept until the System that asked for it has ended.</summary>
internal readonly record struct ScreenLine(string? Key, double? Seconds, ScreenColor? Color, string? Window);

public sealed record ScreenMessage(
    string? Key,
    string Text,
    ScreenColor Color,
    string? Window,
    double? Remaining);

/// <summary>Writes lines of text over the game, for a System that takes it as a parameter.</summary>
public abstract class ScreenPrinter : ISystemParam<ScreenPrinter>
{
    static SystemParam? ISystemParam<ScreenPrinter>.Declare() => SystemParam.Screen();
    static ScreenPrinter ISystemParam<ScreenPrinter>.Bind(SystemContext context, string name) => context.Screen;

    /// <summary>Shows a line of text over the game.</summary>
    /// <param name="text">What it says.</param>
    /// <param name="key">Printing again with the same key replaces the line where it stands.</param>
    /// <param name="seconds">How long it stays: 0 until the next Step, null until it is cleared.</param>
    /// <param name="color">White by default.</param>
    /// <param name="window">The window it is on: every one by default.</param>
    public abstract void Print(string text, string? key = null, double? seconds = ScreenState.DefaultDuration, ScreenColor? color = null, string? window = null);

    /// <summary>Takes away the line of <paramref name="key"/>, or every line.</summary>
    public abstract void Clear(string? key = null);
}

/// <summary>
/// Bounded screen-overlay message store (capacity 32, 1000-char truncation, default 2s duration).
/// Keyed messages keep first-printed order and replace in place; unkeyed follow newest-first.
/// Eviction drops oldest unkeyed first, then oldest keyed.
/// </summary>
public sealed class ScreenState : IDisposable
{
    public const double DefaultDuration = 2.0;
    public const int Capacity = 32;
    public const int MaxTextLength = 1000;
    public const int MinWaitMs = 20;

    public static ResourceDefinition<ScreenState> Resource { get; } =
        ResourceDefinition.DefineObject<ScreenState>("icicle.ScreenMessages", state: false);

    private sealed class Entry(string? key, string text, ScreenColor color, string? window, double duration)
    {
        public string? Key { get; } = key;
        public string Text { get; } = text;
        public ScreenColor Color { get; } = color;
        public string? Window { get; } = window;
        public double Duration { get; } = duration;
        public double Remaining { get; set; } = duration;
    }

    private readonly Lock _gate = new();
    private readonly Func<double?>? _now;
    private readonly Func<bool> _driven;
    private readonly Func<bool> _realTime;
    private readonly Action _changed;

    private readonly List<string> _keyOrder = [];
    private readonly Dictionary<string, Entry> _keyed = new(StringComparer.Ordinal);
    private readonly List<Entry> _others = []; // newest first

    private Timer? _timer;
    private double _timerAt = double.PositiveInfinity;
    private double? _lastClock;
    private bool _disposed;

    public ScreenState(
        Func<double?>? now,
        Func<bool> driven,
        Func<bool> realTime,
        Action changed)
    {
        _now = now;
        _driven = driven;
        _realTime = realTime;
        _changed = changed;
    }

    private int Keep(Func<Entry, bool> stays)
    {
        var before = _keyed.Count + _others.Count;
        for (var i = _keyOrder.Count - 1; i >= 0; i--)
        {
            var k = _keyOrder[i];
            if (!stays(_keyed[k]))
            {
                _keyed.Remove(k);
                _keyOrder.RemoveAt(i);
            }
        }
        for (var i = _others.Count - 1; i >= 0; i--)
        {
            if (!stays(_others[i])) _others.RemoveAt(i);
        }
        return before - (_keyed.Count + _others.Count);
    }

    private int Age(double seconds)
    {
        foreach (var k in _keyOrder) _keyed[k].Remaining -= seconds;
        foreach (var e in _others) e.Remaining -= seconds;
        return Keep(static e => e.Duration == 0.0 || e.Remaining > 1e-9);
    }

    private int Settle()
    {
        var t = _now?.Invoke();
        var passed = t.HasValue && _lastClock.HasValue && _realTime() ? (t.Value - _lastClock.Value) / 1000.0 : 0.0;
        _lastClock = t;
        return passed > 0.0 ? Age(passed) : 0;
    }

    private void Arm()
    {
        if (_disposed || _now is null || !_driven()) return;
        var current = _now();
        if (!current.HasValue) return;
        var next = double.PositiveInfinity;
        foreach (var k in _keyOrder)
        {
            var e = _keyed[k];
            if (e.Duration != 0.0 && e.Remaining < next) next = e.Remaining;
        }
        foreach (var e in _others)
        {
            if (e.Duration != 0.0 && e.Remaining < next) next = e.Remaining;
        }
        if (double.IsPositiveInfinity(next)) return;
        var waitMs = Math.Max(MinWaitMs, (int)Math.Ceiling(Math.Max(0.0, next) * 1000.0));
        var due = current.Value + waitMs;
        if (due >= _timerAt) return;
        _timer?.Dispose();
        _timerAt = due;
        _timer = new Timer(OnTimerTick, null, waitMs, Timeout.Infinite);
    }

    private void OnTimerTick(object? state)
    {
        var notify = false;
        lock (_gate)
        {
            if (_disposed) return;
            _timer?.Dispose();
            _timer = null;
            _timerAt = double.PositiveInfinity;
            if (Settle() > 0) notify = true;
            Arm();
        }
        if (notify) _changed();
    }

    /// <inheritdoc cref="ScreenPrinter.Print"/>
    public void Print(string text, string? key = null, double? seconds = DefaultDuration, ScreenColor? color = null, string? window = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            Settle();
            var shown = text.Length > MaxTextLength ? $"{text[..(MaxTextLength - 1)]}…" : text;
            var entry = new Entry(key, shown, color ?? ScreenColor.White, window, seconds ?? double.PositiveInfinity);
            if (key is null)
            {
                _others.Insert(0, entry);
            }
            else
            {
                if (!_keyed.ContainsKey(key)) _keyOrder.Add(key);
                _keyed[key] = entry;
            }

            if (_keyed.Count + _others.Count > Capacity)
            {
                if (_others.Count > (key is null ? 1 : 0))
                {
                    _others.RemoveAt(_others.Count - 1);
                }
                else if (_keyOrder.Count > 0)
                {
                    var oldestKey = _keyOrder[0];
                    _keyOrder.RemoveAt(0);
                    _keyed.Remove(oldestKey);
                }
            }
            Arm();
        }
        _changed();
    }

    public int Clear(string? key = null)
    {
        int cleared;
        lock (_gate)
        {
            Settle();
            cleared = Keep(e => key is not null && !string.Equals(e.Key, key, StringComparison.Ordinal));
        }
        if (cleared > 0) _changed();
        return cleared;
    }

    public IReadOnlyList<ScreenMessage> Read()
    {
        lock (_gate)
        {
            Settle();
            Arm();
            var list = new List<ScreenMessage>(_keyOrder.Count + _others.Count);
            foreach (var k in _keyOrder)
            {
                var e = _keyed[k];
                list.Add(new ScreenMessage(e.Key, e.Text, e.Color, e.Window, double.IsPositiveInfinity(e.Remaining) ? null : e.Remaining));
            }
            foreach (var e in _others)
            {
                list.Add(new ScreenMessage(e.Key, e.Text, e.Color, e.Window, double.IsPositiveInfinity(e.Remaining) ? null : e.Remaining));
            }
            return list;
        }
    }

    public void Step(double dt)
    {
        lock (_gate)
        {
            Settle();
            Keep(static e => e.Duration != 0.0);
            if (dt > 0.0) Age(dt);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            _timerAt = double.NegativeInfinity;
        }
    }
}
