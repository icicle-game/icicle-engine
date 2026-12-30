namespace Icicle.Core;

/// <summary>Result of reading records from a <see cref="RingFeed{T}"/>.</summary>
public readonly record struct FeedReadResult<T>(IReadOnlyList<T> Records, long Cursor);

/// <summary>
/// Bounded cursor-indexed ring buffer retaining the newest <see cref="Capacity"/> entries.
/// Gaps occupy a cursor position without storing a record.
/// </summary>
public sealed class RingFeed<T>
{
    private readonly Lock _sync = new();
    private readonly Optional<T>[] _slots;
    private long _end;

    public RingFeed(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        _slots = new Optional<T>[capacity];
    }

    public int Capacity { get; }

    /// <summary>Cursor of the oldest slot still retained.</summary>
    public long Start
    {
        get { lock (_sync) return Math.Max(0, _end - Capacity); }
    }

    /// <summary>Cursor immediately past the newest slot.</summary>
    public long End
    {
        get { lock (_sync) return _end; }
    }

    /// <summary>Most recently pushed record, or <see cref="Optional{T}.None"/> when empty or latest is a gap.</summary>
    public Optional<T> Latest
    {
        get
        {
            lock (_sync)
            {
                var start = Math.Max(0, _end - Capacity);
                for (var c = _end - 1; c >= start; c--)
                {
                    var slot = _slots[c % Capacity];
                    if (slot.HasValue) return slot;
                }
                return Optional<T>.None;
            }
        }
    }

    public void Push(T record)
    {
        lock (_sync)
            _slots[_end++ % Capacity] = Optional<T>.Some(record);
    }

    /// <summary>Advances the cursor by one without storing a record.</summary>
    public void PushGap()
    {
        lock (_sync)
            _slots[_end++ % Capacity] = Optional<T>.None;
    }

    /// <summary>
    /// Reads up to <paramref name="limit"/> matching records starting at <paramref name="cursor"/>.
    /// Cursors older than <see cref="Start"/> or past <see cref="End"/> begin at <see cref="Start"/>.
    /// </summary>
    public FeedReadResult<T> ReadSince(
        long cursor = 0,
        int limit = int.MaxValue,
        Func<T, bool>? where = null)
    {
        var list = new List<T>();
        lock (_sync)
        {
            var start = Math.Max(0, _end - Capacity);
            var pos = cursor > _end ? start : Math.Max(cursor, start);
            for (; pos < _end && list.Count < limit; pos++)
            {
                var slot = _slots[pos % Capacity];
                if (slot.HasValue && (where is null || where(slot.Value)))
                {
                    list.Add(slot.Value);
                }
            }
            return new FeedReadResult<T>(list, pos);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            Array.Clear(_slots);
            _end = 0;
        }
    }
}
