using System.Buffers;
using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>One authoritative stream of inputs. The first packet for a tick wins until Advance seals it.</summary>
public sealed class InputWindow<TInput> where TInput : unmanaged
{
    private readonly TInput?[] _pending;
    public long Tick { get; private set; }

    public InputWindow(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _pending = new TInput?[capacity];
    }

    public bool Submit(long tick, TInput input)
    {
        if (tick <= Tick || tick - Tick > _pending.Length) return false;
        ref var slot = ref _pending[tick % _pending.Length];
        if (slot.HasValue) return false;
        slot = input;
        return true;
    }

    public TInput Advance(TInput fallback)
    {
        Tick = checked(Tick + 1);
        ref var slot = ref _pending[Tick % _pending.Length];
        TInput value = slot ?? fallback;
        slot = null;
        return value;
    }
}

public readonly record struct ConfirmedTick<TState, TOutput>(long Tick, TState State, TOutput Output)
    where TState : unmanaged where TOutput : unmanaged;

public enum Confirmation { Buffered, Accepted, Corrected, Duplicate, Conflict, OutOfWindow }

/// <summary>
/// Predicts one value-type simulation at fixed tick boundaries. The reducer must be pure and its
/// state must include its own random stream. Drain confirmed outputs before advancing the window.
/// </summary>
public sealed class RollbackSession<TState, TInput, TOutput>
    where TState : unmanaged, IEquatable<TState>
    where TInput : unmanaged
    where TOutput : unmanaged, IEquatable<TOutput>
{
    private struct Slot
    {
        public TInput Input;
        public TState Predicted;
        public ConfirmedTick<TState, TOutput>? Authority;
    }

    private readonly Func<TState, TInput, (TState State, TOutput Output)> _step;
    private readonly Slot[] _history;
    private long _delivered;
    public long Tick { get; private set; }
    public long Confirmed { get; private set; }
    public long ReplayedTicks { get; private set; }
    public TState State { get; private set; }
    public long HistoryBytes => (long)_history.Length * Unsafe.SizeOf<Slot>();

    public RollbackSession(TState initial, Func<TState, TInput, (TState State, TOutput Output)> step, int capacity)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _step = step;
        State = initial;
        _history = new Slot[capacity];
    }

    private ref Slot At(long tick) => ref _history[tick % _history.Length];

    public TState Predict(TInput input)
    {
        if (Tick - _delivered >= _history.Length)
            throw new InvalidOperationException("Prediction window full. Wait for confirmation and consume confirmed ticks.");
        long next = checked(Tick + 1);
        var result = _step(State, input);
        At(next) = new Slot { Input = input, Predicted = result.State };
        Tick = next;
        State = result.State;
        return State;
    }

    public Confirmation Receive(ConfirmedTick<TState, TOutput> frame)
    {
        if (frame.Tick <= 0 || frame.Tick > Tick) return Confirmation.OutOfWindow;
        if (frame.Tick <= _delivered) return Confirmation.Duplicate;
        ref var slot = ref At(frame.Tick);
        if (slot.Authority is { } previous)
            return previous == frame ? Confirmation.Duplicate : Confirmation.Conflict;
        if (frame.Tick != Confirmed + 1)
        {
            slot.Authority = frame;
            return Confirmation.Buffered;
        }

        long last = frame.Tick;
        while (last < Tick && At(last + 1).Authority.HasValue) last++;
        // All earlier snapshots are superseded by this authoritative state. Their effects
        // remain available in tick order, including when the last prediction was correct.
        var authoritative = last == frame.Tick ? frame.State : At(last).Authority!.Value.State;
        var correction = !At(last).Predicted.Equals(authoritative);
        if (correction)
        {
            int count = (int)(Tick - last);
            var replay = ArrayPool<TState>.Shared.Rent(count);
            try
            {
                var next = authoritative;
                for (int i = 0; i < count; i++)
                    replay[i] = next = _step(next, At(last + i + 1).Input).State;
                for (int i = 0; i < count; i++)
                    At(last + i + 1).Predicted = replay[i];
                State = next;
                ReplayedTicks += count;
            }
            finally { ArrayPool<TState>.Shared.Return(replay); }
        }
        slot.Authority = frame;
        Confirmed = last;
        return correction ? Confirmation.Corrected : Confirmation.Accepted;
    }

    public bool TryTakeConfirmed(out ConfirmedTick<TState, TOutput> frame)
    {
        if (_delivered == Confirmed)
        {
            frame = default;
            return false;
        }
        ref var slot = ref At(++_delivered);
        frame = slot.Authority!.Value;
        slot = default;
        return true;
    }
}
