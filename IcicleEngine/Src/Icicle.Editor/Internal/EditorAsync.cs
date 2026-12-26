using System.Collections.Concurrent;
using System.Text.Json;
using Icicle.Core;

namespace Icicle.Editor;

/// <summary>Unexpected non-boundary exception captured from an Editor background task or handler.</summary>
public sealed record EditorAsyncFailure(string Context, Exception Exception);

/// <summary>
/// Main-thread frame pump for Editor async work: installs a queued <see cref="SynchronizationContext"/>
/// so UI state continuations execute during <see cref="Drain"/> rather than racing on the ThreadPool,
/// and routes unexpected exceptions to a structured sink instead of silently swallowing bugs.
/// </summary>
public sealed class EditorTaskPump
{
    private const int DefaultMaxDrainPerStep = 256;

    private readonly Action<EditorAsyncFailure>? _onError;
    private readonly Action? _requestFrame;
    private readonly ConcurrentQueue<Action> _continuations = new();
    private readonly ConcurrentQueue<EditorAsyncFailure> _failures = new();
    private readonly PumpSyncContext _syncContext;

    public EditorTaskPump(Action<EditorAsyncFailure>? onError = null, Action? requestFrame = null)
    {
        _onError = onError;
        _requestFrame = requestFrame;
        _syncContext = new PumpSyncContext(this);
    }

    public int PendingContinuations => _continuations.Count;
    public int PendingFailures => _failures.Count;

    /// <summary>The context whose posts run on the next <see cref="Drain"/>; awaits started under it resume there.</summary>
    public SynchronizationContext Context => _syncContext;

    /// <summary>Runs <paramref name="work"/> synchronously under this pump's <see cref="SynchronizationContext"/>.</summary>
    public void RunScoped(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_syncContext);
        try
        {
            work();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
    }

    /// <summary>Launches <paramref name="work"/> under this pump, recording any unexpected exception instead of swallowing it.</summary>
    public void RunBackground(Func<CancellationToken, Task> work, string context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentException.ThrowIfNullOrEmpty(context);
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_syncContext);
        Task task;
        try
        {
            task = work(cancellationToken);
        }
        catch (Exception ex)
        {
            RecordException(context, ex);
            return;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
        TrackOnPump(task, context);
    }

    /// <summary>Launches <paramref name="work"/> under this pump without a cancellation token.</summary>
    public void RunBackground(Func<Task> work, string context)
    {
        ArgumentNullException.ThrowIfNull(work);
        RunBackground(_ => work(), context);
    }

    /// <summary>Posts <paramref name="callback"/> to run on the next <see cref="Drain"/> on the Editor's thread.</summary>
    public void Post(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _continuations.Enqueue(callback);
        _requestFrame?.Invoke();
    }

    /// <summary>
    /// Starts <paramref name="work"/> on the next <see cref="Drain"/>, so it and its awaits run on the Editor's thread.
    /// The returned task completes with its outcome; its continuations never run inline on the Editor's thread.
    /// </summary>
    public Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var outcome = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => _ = ForwardAsync(work, outcome));
        return outcome.Task;
    }

    // Never faults: every outcome of the work goes to its caller.
    private static async Task ForwardAsync<T>(Func<Task<T>> work, TaskCompletionSource<T> outcome)
    {
        try
        {
            outcome.TrySetResult(await work());
        }
        catch (Exception ex)
        {
            outcome.TrySetException(ex);
        }
    }

    /// <summary>Executes queued async continuations and flushes captured failures on the Editor frame thread.</summary>
    public int Drain(int maxItems = DefaultMaxDrainPerStep)
    {
        var executed = 0;
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_syncContext);
        try
        {
            while (executed < maxItems && _continuations.TryDequeue(out var next))
            {
                executed++;
                try
                {
                    next();
                }
                catch (Exception ex)
                {
                    RecordException("editor.continuation", ex);
                }
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
        FlushFailures();
        if (!_continuations.IsEmpty)
            _requestFrame?.Invoke();
        return executed;
    }

    /// <summary>Drains all pending unexpected failures into <paramref name="sink"/>.</summary>
    public void DrainFailures(Action<EditorAsyncFailure> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        while (_failures.TryDequeue(out var failure))
            sink(failure);
    }

    internal void TrackOnPump(Task? task, string context)
    {
        if (task is null || task.IsCompletedSuccessfully || task.IsCanceled) return;
        if (task.IsFaulted)
        {
            RecordException(context, task.Exception!);
            return;
        }
        task.ContinueWith(
            static (faulted, state) =>
            {
                var (owner, ctx) = ((EditorTaskPump, string))state!;
                if (faulted.Exception is { } ex)
                    owner.RecordException(ctx, ex);
            },
            (this, context),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal void RecordException(string context, Exception ex)
    {
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.Flatten().InnerExceptions)
                RecordSingle(context, inner);
            return;
        }
        RecordSingle(context, ex);
    }

    private void RecordSingle(string context, Exception ex)
    {
        if (EditorAsync.IsExpectedBoundaryError(ex)) return;
        _failures.Enqueue(new EditorAsyncFailure(context, ex));
        _requestFrame?.Invoke();
    }

    private void FlushFailures()
    {
        if (_onError is null) return;
        while (_failures.TryDequeue(out var failure))
            _onError(failure);
    }

    internal static EditorTaskPump? Current =>
        (SynchronizationContext.Current as PumpSyncContext)?.Owner;

    private sealed class PumpSyncContext(EditorTaskPump owner) : SynchronizationContext
    {
        public EditorTaskPump Owner { get; } = owner;

        public override void Post(SendOrPostCallback d, object? state) =>
            Owner.Post(() => d(state));

        public override void Send(SendOrPostCallback d, object? state) =>
            d(state);

        public override SynchronizationContext CreateCopy() => this;
    }
}

/// <summary>
/// Shared helper replacing fire-and-forget discards and silent <c>catch {}</c> blocks across Editor panels.
/// Zero-allocation fast path when a task completes synchronously; unexpected exceptions are forwarded to the
/// active <see cref="EditorTaskPump"/> or <see cref="UnexpectedError"/> instead of being swallowed.
/// </summary>
public static class EditorAsync
{
    public static event Action<EditorAsyncFailure>? UnexpectedError;

    /// <summary>
    /// Returns <see langword="true"/> for every transient failure (<see cref="AppSession.IsTransient"/>) and for the
    /// refusals an App or the file system gives the same way every time: a missing method, target or Entity, a wrong
    /// state, a file that changed meanwhile, a forbidden write, or denied file access. Programming bugs such as <see cref="NullReferenceException"/> return
    /// <see langword="false"/>.
    /// </summary>
    public static bool IsExpectedBoundaryError(Exception ex) => AppSession.IsTransient(ex) || ex switch
    {
        IcicleError err => err.Code is IcicleErrorCodes.MethodNotFound
            or IcicleErrorCodes.NotFound
            or IcicleErrorCodes.NoEntity
            or IcicleErrorCodes.BadState
            or IcicleErrorCodes.Conflict
            or IcicleErrorCodes.Forbidden,
        UnauthorizedAccessException => true,
        AggregateException agg => agg.Flatten().InnerExceptions.All(IsExpectedBoundaryError),
        _ => false,
    };

    /// <summary>Returns <see langword="true"/> for expected boundary errors plus parsing errors on persisted documents.</summary>
    public static bool IsExpectedParseOrIoError(Exception ex) =>
        IsExpectedBoundaryError(ex) || ex is FormatException or InvalidDataException or JsonException;

    /// <summary>Observes <paramref name="task"/> with zero allocation when already completed successfully.</summary>
    public static void Track(Task? task, string context)
    {
        if (task is null || task.IsCompletedSuccessfully || task.IsCanceled) return;
        if (EditorTaskPump.Current is { } pump)
        {
            pump.TrackOnPump(task, context);
            return;
        }
        if (task.IsFaulted)
        {
            ReportIfUnexpected(context, task.Exception!);
            return;
        }
        task.ContinueWith(
            static (faulted, state) =>
            {
                if (faulted.Exception is { } ex)
                    ReportIfUnexpected((string)state!, ex);
            },
            context,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Invokes <paramref name="work"/> and observes any unexpected exception.</summary>
    public static void Run(Func<Task> work, string context)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (EditorTaskPump.Current is { } pump)
        {
            pump.RunBackground(work, context);
            return;
        }
        try
        {
            Track(work(), context);
        }
        catch (Exception ex)
        {
            ReportIfUnexpected(context, ex);
        }
    }

    /// <summary>Awaits <paramref name="task"/> for serial queue ordering without rethrowing caller-owned failures.</summary>
    public static async Task IgnoreForQueueAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // Callers holding the underlying task observe its exception; the serial queue only awaits completion.
        }
    }

    /// <summary>Reports <paramref name="ex"/> unless it is an expected boundary error.</summary>
    public static void ReportIfUnexpected(string context, Exception ex)
    {
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.Flatten().InnerExceptions)
                ReportSingle(context, inner);
            return;
        }
        ReportSingle(context, ex);
    }

    /// <summary>Reports <paramref name="ex"/> unless it is an expected boundary or parse error.</summary>
    public static void ReportIfUnexpectedParseOrIo(string context, Exception ex)
    {
        if (IsExpectedParseOrIoError(ex)) return;
        ReportIfUnexpected(context, ex);
    }

    private static void ReportSingle(string context, Exception ex)
    {
        if (IsExpectedBoundaryError(ex)) return;
        if (EditorTaskPump.Current is { } pump)
        {
            pump.RecordException(context, ex);
            return;
        }
        UnexpectedError?.Invoke(new EditorAsyncFailure(context, ex));
    }
}
