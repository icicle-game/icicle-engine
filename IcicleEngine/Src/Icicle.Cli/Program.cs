using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Icicle.Host.Native;
using Icicle.IO;

namespace Icicle.Cli;

/// <summary>Single desktop entry point (<c>icicle</c>): bare launch opens the GPU Editor without a console window; subcommands run CLI tools or attached services such as <c>icicle mcp</c>.</summary>
public static partial class Program
{
    private const int AttachParentProcess = -1;

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int dwProcessId);

    public static async Task<int> Main(string[] args)
    {
        var capture = false;
        if (OperatingSystem.IsWindows() && HasDetachedStdStreams())
            capture = IsWindowedGuiLaunch(args) || !AttachConsole(AttachParentProcess);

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

        using var outBuf = capture ? new StringWriter(CultureInfo.InvariantCulture) : null;
        using var errBuf = capture ? new StringWriter(CultureInfo.InvariantCulture) : null;

        try
        {
            var io = capture
                ? new CliIo(outBuf!, errBuf!, TextReader.Null)
                : new CliIo(Console.Out, Console.Error, Console.In);
            var code = await CliApp.RunAsync(args, io, cancellationToken: cts.Token).ConfigureAwait(false);
            if (code != 0 && capture)
                TryWriteCrashLog($"Exit code {code}\n{errBuf}\n{outBuf}");
            return code;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (capture)
                TryWriteCrashLog(ex.ToString());
            else
                Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            sigTerm?.Dispose();
        }
    }

    private static bool IsWindowedGuiLaunch(string[] args)
    {
        if (args.Length == 0)
            return true;
        if (args[0] is not ("editor" or "desktop"))
            return false;
        return !CliFlagParser.HasHelpFlag(args)
            && !args.Contains("--serve", StringComparer.Ordinal);
    }

    private static bool HasDetachedStdStreams()
    {
        using var stdout = Console.OpenStandardOutput();
        using var stderr = Console.OpenStandardError();
        return ReferenceEquals(stdout, Stream.Null) && ReferenceEquals(stderr, Stream.Null);
    }

    private static void TryWriteCrashLog(string text)
    {
        try
        {
            var dir = UserConfigPaths.UserConfigDir();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "editor-crash.log");
            var entry = $"[{DateTimeOffset.UtcNow:O}]\n{text.Trim()}\n\n";
            File.AppendAllText(path, entry, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // Ignore logging failures when exiting from a detached GUI process.
        }
    }
}
