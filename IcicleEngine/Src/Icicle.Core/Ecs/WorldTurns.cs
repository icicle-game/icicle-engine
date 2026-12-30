namespace Icicle.Core;

/// <summary>
/// Whose turn it is on an App's World. Turns never overlap, whichever threads take them. A turn is a Step or Redraw with
/// its listeners, an Inspection handler until it first suspends, one of its sections after an await, the epilogue of its
/// call, or the start of disposal. A suspended call holds no turn: it may be waiting for a Step.
/// <para>
/// The thread that has the turn may take another inside it, as a handler that steps its App or a listener that calls a
/// method does; only while Systems run it may not, because the World is half stepped. A turn may take one of another App
/// inside it. The Editor App does so with the App it edits, never the other way round, so no two threads wait for each other.
/// </para>
/// </summary>
internal sealed class WorldTurns
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _depth;
    private volatile bool _systemsRun;
    private volatile bool _closed;

    /// <summary>Whether the Systems of a Step or Redraw run now, on any thread. Set only by the turn that runs them.</summary>
    public bool SystemsRun
    {
        get => _systemsRun;
        set => _systemsRun = value;
    }

    /// <summary>Whether disposal began: a turn may still begin, but finds <see cref="Turn.Open"/> false and must leave the World alone.</summary>
    public bool Closed => _closed;

    /// <summary>Waits for another thread's turn to end, then begins one that lasts until the result is disposed.</summary>
    public Turn Begin()
    {
        if (_systemsRun && _gate.IsHeldByCurrentThread)
            throw new InvalidOperationException("This thread is running a Step or Redraw of the App; code that waits for a Step boundary cannot run inside one.");
        _gate.Enter();
        _depth++;
        return new Turn(this);
    }

    /// <summary>Closes the World to every later turn. The result completes once the turn this was called in, if any, has ended.</summary>
    public Task Close()
    {
        using (Begin()) _closed = true;
        return _over.Task;
    }

    public readonly ref struct Turn(WorldTurns turns)
    {
        public bool Open => !turns._closed;

        public void Dispose()
        {
            if (--turns._depth == 0 && turns._closed) turns._over.TrySetResult();
            turns._gate.Exit();
        }
    }
}
