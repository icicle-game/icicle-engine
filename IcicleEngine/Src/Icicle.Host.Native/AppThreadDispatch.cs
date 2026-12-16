using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Host.Native;

/// <summary>Starts every client request on the App Thread, between its frames.</summary>
public static class AppThreadDispatch
{
    /// <summary>
    /// Wraps <paramref name="send"/> so each request starts inside work queued by <paramref name="post"/>, which
    /// returns a task that faults when the App Thread drops the work instead of running it. The reply completes off
    /// the App Thread; a dropped request fails with <see cref="IcicleErrorCodes.Disconnected"/>.
    /// </summary>
    public static ProtocolSend Serve(ProtocolSend send, Func<Action, Task> post)
    {
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(post);
        return (message, ct) =>
        {
            // Asynchronous continuations keep the client's next read and write off the App Thread.
            var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            post(() => Start(send, message, reply, ct)).ContinueWith(
                static (posted, state) =>
                {
                    if (posted.Exception is not null)
                    {
                        ((TaskCompletionSource<string?>)state!).TrySetException(
                            new IcicleError(IcicleErrorCodes.Disconnected, "The App Thread has stopped."));
                    }
                },
                reply,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return reply.Task;
        };
    }

    private static void Start(ProtocolSend send, string message, TaskCompletionSource<string?> reply, CancellationToken ct)
    {
        Task<string?> sent;
        try
        {
            sent = send(message, ct);
        }
        catch (Exception ex)
        {
            reply.TrySetException(ex);
            return;
        }
        sent.ContinueWith(
            static (done, state) => ((TaskCompletionSource<string?>)state!).TrySetFromTask(done),
            reply,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
