using Icicle.Core.Protocol;
using Icicle.Host.Native;

namespace Icicle.Host.Desktop;

/// <summary>Dedicated single OS thread and FIFO work queue for native window and surface operations.</summary>
internal sealed class DesktopWindowThread : IDisposable
{
    private abstract class WorkItem
    {
        public abstract void Execute();
        public abstract void Fail(Exception error);
    }

    private sealed class WorkItem<T>(Func<T> func) : WorkItem
    {
        private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Task => _tcs.Task;

        public override void Execute()
        {
            try
            {
                _tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }

        public override void Fail(Exception error) => _tcs.TrySetException(error);
    }

    private readonly object _gate = new();
    private readonly Queue<WorkItem> _queue = new();
    private readonly Thread _thread;
    private readonly int _threadId;
    private volatile bool _disposed;
    // Set while the thread blocks on window events; Enqueue and Wake call it to end the wait.
    private Action? _wake;

    public DesktopWindowThread()
    {
        _thread = new Thread(Run)
        {
            Name = "icicle-window",
            IsBackground = true,
        };
        _threadId = _thread.ManagedThreadId;
        _thread.Start();
    }

    public int ManagedThreadId => _threadId;

    public bool IsCurrentThread => Environment.CurrentManagedThreadId == _threadId;

    public void Invoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsCurrentThread)
        {
            action();
            return;
        }
        Enqueue(new WorkItem<bool>(() =>
        {
            action();
            return true;
        })).GetAwaiter().GetResult();
    }

    public T Invoke<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsCurrentThread)
            return func();
        return Enqueue(new WorkItem<T>(func)).GetAwaiter().GetResult();
    }

    public Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return InvokeAsync(() =>
        {
            action();
            return true;
        });
    }

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (_disposed)
            return Task.FromException<T>(new ObjectDisposedException(nameof(DesktopWindowThread)));
        if (IsCurrentThread)
        {
            try
            {
                return Task.FromResult(func());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }
        return Enqueue(new WorkItem<T>(func));
    }

    /// <summary>Starts each request of <paramref name="send"/> on this thread, between frames; once it is disposed, requests fail with Disconnected.</summary>
    public ProtocolSend Serve(ProtocolSend send) => AppThreadDispatch.Serve(send, InvokeAsync);

    /// <summary>On this thread, before a blocking wait: arms <paramref name="wake"/> for <see cref="Wake"/> and new work; returns false when work is already queued.</summary>
    public bool ArmWake(Action wake)
    {
        lock (_gate)
        {
            if (_queue.Count > 0 || _disposed) return false;
            _wake = wake;
            return true;
        }
    }

    public void DisarmWake()
    {
        lock (_gate) _wake = null;
    }

    /// <summary>Ends the wait armed by <see cref="ArmWake"/>, if any; safe from any thread.</summary>
    public void Wake()
    {
        Action? wake;
        lock (_gate) wake = _wake;
        wake?.Invoke();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Monitor.PulseAll(_gate);
        }
        DrainDisposed();
        if (!IsCurrentThread)
            _thread.Join();
    }

    private void DrainDisposed()
    {
        while (true)
        {
            WorkItem item;
            lock (_gate)
            {
                if (_queue.Count == 0) return;
                item = _queue.Dequeue();
            }
            item.Fail(new ObjectDisposedException(nameof(DesktopWindowThread)));
        }
    }

    private Task<T> Enqueue<T>(WorkItem<T> item)
    {
        Action? wake;
        lock (_gate)
        {
            if (_disposed)
            {
                item.Fail(new ObjectDisposedException(nameof(DesktopWindowThread)));
                return item.Task;
            }
            _queue.Enqueue(item);
            Monitor.Pulse(_gate);
            wake = _wake;
        }
        wake?.Invoke();
        return item.Task;
    }

    private void Run()
    {
        while (true)
        {
            WorkItem item;
            lock (_gate)
            {
                while (_queue.Count == 0 && !_disposed)
                    Monitor.Wait(_gate);
                if (_disposed)
                    break;
                item = _queue.Dequeue();
            }
            item.Execute();
        }
    }
}
