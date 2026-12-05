using System.Runtime.InteropServices;

namespace Icicle.Cli;

/// <summary>Process entry point for the <c>icicle</c> CLI with graceful SIGINT/SIGTERM handling.</summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        var signaled = 0;

        bool TryGracefulStop()
        {
            if (Interlocked.Exchange(ref signaled, 1) != 0)
                return false;
            try { cts.Cancel(); } catch { /* Already disposed. */ }
            return true;
        }

        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            if (TryGracefulStop())
                e.Cancel = true;
        };
        Console.CancelKeyPress += onCancel;

        PosixSignalRegistration? sigTerm = null;
        if (!OperatingSystem.IsWindows())
        {
            sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                if (TryGracefulStop())
                    ctx.Cancel = true;
            });
        }

        try
        {
            return await CliApp.RunAsync(
                args,
                new CliIo(Console.Out, Console.Error, Console.In),
                cancellationToken: cts.Token).ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            sigTerm?.Dispose();
        }
    }
}
