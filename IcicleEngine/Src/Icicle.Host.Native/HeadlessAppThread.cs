using System.Threading.Channels;
using Icicle.Core.Protocol;

namespace Icicle.Host.Native;

/// <summary>
/// The App Thread of an App Host that has no window. It runs the host's frames and the start of every client request
/// one at a time, so a request never meets an App in the middle of a Step, and a paused App still Redraws when a
/// request asks for it. A frame asked for once the thread has started runs one 60 Hz frame period later, so an App that
/// asks for every frame steps at most about 60 times a second. A frame asked for before <see cref="Start"/> runs first,
/// so every App the host starts with steps before a client can reach it.
/// </summary>
/// <param name="clock">The clock that times frames; the system clock when left out.</param>
public sealed class HeadlessAppThread(TimeProvider? clock = null)
{
    private static readonly TimeSpan FramePeriod = TimeSpan.FromMilliseconds(NativeAppHost.DefaultFrameMs);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long _origin = (clock ?? TimeProvider.System).GetTimestamp();
    private Thread? _thread;

    /// <summary>Starts the thread; work queued before it runs first.</summary>
    public void Start()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "icicle-app" };
        Volatile.Write(ref _thread, thread);
        thread.Start();
    }

    /// <summary>The frame scheduler to pass as <see cref="NativeAppHostOptions.RequestFrame"/>.</summary>
    public void RunFrame(Action<double> frame)
    {
        if (Volatile.Read(ref _thread) is null)
            Queue(frame);
        else
            _ = QueueLaterAsync(frame);
    }

    /// <summary>Starts each request of <paramref name="send"/> on this thread; once it has stopped, requests fail with Disconnected.</summary>
    public ProtocolSend Serve(ProtocolSend send) => AppThreadDispatch.Serve(send, work =>
        _work.Writer.TryWrite(work) ? Task.CompletedTask : Task.FromException(new ChannelClosedException()));

    /// <summary>Runs the work already queued, then ends the thread.</summary>
    public Task StopAsync()
    {
        _work.Writer.TryComplete();
        return _thread is null ? Task.CompletedTask : _stopped.Task;
    }

    private void Queue(Action<double> frame) =>
        _work.Writer.TryWrite(() => frame(_clock.GetElapsedTime(_origin).TotalMilliseconds));

    private async Task QueueLaterAsync(Action<double> frame)
    {
        await Task.Delay(FramePeriod, _clock).ConfigureAwait(false);
        Queue(frame);
    }

    private void Run()
    {
        var reader = _work.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var work))
                work();
        }
        _stopped.TrySetResult();
    }
}
