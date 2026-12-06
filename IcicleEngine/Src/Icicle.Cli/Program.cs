using System.Runtime.InteropServices;
using System.Text;
using Icicle.Host.Native;
using Icicle.IO;

namespace Icicle.Cli;

/// <summary>Single desktop entry point (<c>icicle</c>): bare launch opens the GPU Editor without a console window; subcommands run CLI tools or attached services such as <c>icicle mcp</c>.</summary>
public static partial class Program
{
    private const int AttachParentProcess = -1;
    private const int MaxCrashLogChars = 64 * 1024;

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

        using var outBuf = capture ? new BoundedTextWriter(MaxCrashLogChars) : null;
        using var errBuf = capture ? new BoundedTextWriter(MaxCrashLogChars) : null;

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

    internal static bool IsWindowedGuiLaunch(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
            return true;
        if (args[0] is not ("editor" or "desktop"))
            return false;
        if (CliFlagParser.HasHelpFlag(args))
            return false;
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
                break;
            if ((args[0] == "editor" && arg == "--serve") || arg == "--headless")
                return false;
        }
        return true;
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
            var path = Path.Combine(dir, "icicle-crash.log");
            var entry = $"[{DateTimeOffset.UtcNow:O}]\n{text.Trim()}\n\n";
            File.AppendAllText(path, entry, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // Ignore logging failures when exiting from a detached GUI process.
        }
    }

    private sealed class BoundedTextWriter(int maxChars) : TextWriter
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _buffer = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                if (_buffer.Length < maxChars)
                    _buffer.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return;
            lock (_gate)
            {
                var remaining = maxChars - _buffer.Length;
                if (remaining > 0)
                    _buffer.Append(value, 0, Math.Min(value.Length, remaining));
            }
        }

        public override string ToString()
        {
            lock (_gate)
                return _buffer.ToString();
        }
    }
}
