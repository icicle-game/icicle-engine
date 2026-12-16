using System.Diagnostics;
using System.Threading.Channels;
using Icicle.Core.Protocol;

namespace Icicle.Host.Native;

/// <summary>
/// The App Thread of an App Host that has no window. It runs the host's frames and the start of every client request
/// one at a time, so a request never meets an App in the middle of a Step, and a paused App still Redraws when a
/// request asks for it.
/// </summary>
/// <param name="paced">
/// Whether a requested frame waits one frame period first, like the frames of an App Host without
/// <see cref="NativeAppHostOptions.RequestFrame"/>; otherwise it runs next.
/// </param>
public sealed class HeadlessAppThread(bool paced = false)
{
    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long _origin = Stopwatch.GetTimestamp();
    private Thread? _thread;

    /// <summary>Starts the thread; work queued before it runs first.</summary>
    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "icicle-app" };
        _thread.Start();
    }

    /// <summary>The frame scheduler to pass as <see cref="NativeAppHostOptions.RequestFrame"/>.</summary>
    public void RunFrame(Action<double> frame)
    {
        if (paced)
            _ = QueueLaterAsync(frame);
        else
            Queue(frame);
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
        _work.Writer.TryWrite(() => frame(Stopwatch.GetElapsedTime(_origin).TotalMilliseconds));

    private async Task QueueLaterAsync(Action<double> frame)
    {
        await Task.Delay(NativeAppHost.DefaultFrameMs).ConfigureAwait(false);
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
