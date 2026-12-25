namespace Icicle.Editor;

/// <summary>
/// One repeated read of a hosted App. At most one read is in flight; <see cref="Tick"/> starts the next one no sooner
/// than the interval after the last, and only its owner's ticks while it needs the answer make it read at all.
/// An answer is applied only when the poll was not forgotten meanwhile: replacing the App forgets it, and so does an
/// owner whose reads depend on its own state when that state changes.
/// A failed read applies nothing and is reported unless it is an expected boundary error; the next due tick reads again.
/// </summary>
public sealed class AppPoll
{
    private readonly string _name;
    private readonly double _interval;
    private readonly Func<Task<Action>> _read;
    private Task? _reading;
    private double _started = double.NegativeInfinity;
    private int _era;

    /// <param name="read">Reads the App and returns what applies the answer.</param>
    internal AppPoll(string name, double interval, Func<Task<Action>> read)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _name = name;
        _interval = interval;
        _read = read ?? throw new ArgumentNullException(nameof(read));
    }

    /// <summary>The read in flight, if any.</summary>
    internal Task? InFlight => _reading;

    /// <summary>Once per frame while the owner needs the answer: starts a read when none is in flight and the interval has passed.</summary>
    public void Tick(double now)
    {
        if (_reading is not null || now - _started < _interval) return;
        _started = now;
        EditorAsync.Track(PullAsync(), _name);
    }

    /// <summary>Joins the read in flight, or starts one now; a failed read throws here.</summary>
    public Task PullAsync()
    {
        if (_reading is not null) return _reading;
        var era = _era;
        var task = ReadAsync(era);
        // A read forgotten while it started must not hold the place of the next one.
        if (!task.IsCompleted && era == _era) _reading = task;
        return task;
    }

    /// <summary>Drops the answer of the read in flight and lets the next tick read at once.</summary>
    public void Forget()
    {
        _era++;
        _reading = null;
        _started = double.NegativeInfinity;
    }

    private async Task ReadAsync(int era)
    {
        try
        {
            var apply = await _read();
            if (era == _era) apply();
        }
        finally
        {
            if (era == _era) _reading = null;
        }
    }
}
