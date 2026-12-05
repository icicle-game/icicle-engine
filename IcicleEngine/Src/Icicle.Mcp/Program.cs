using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Mcp;

/// <summary>CLI entry point for <c>icicle-mcp</c>.</summary>
public static class Program
{
    private static readonly FlagSpec[] Flags =
    [
        new("url", "A running App's endpoint; auto or auto/<appId> reads it from the Project's .icicle/endpoint.json", "<endpoint>"),
        new("read-only", "Refuses write and control methods", IsBoolean: true),
        new("timeout", "How long to wait for each answer", "<ms>"),
        new("mode", "Runs Simulation Systems in play only", "edit|play"),
        new("without", "Leaves a Plugin out", "<plugin>", Multiple: true),
        new("config", "A Plugin's config", "<plugin>=<JSON object>", Multiple: true),
        new("scene", "A Scene file from the Project root, or the working directory for a Game module; the start Scene by default", "<file>"),
        new("assets", "The directory of the assets, from the working directory; the Project's by default", "<dir>"),
        new("seed", "The random seed; 0 by default", "<n>"),
        new("executor", "auto, single or parallel", "auto|single|parallel"),
        new("threads", "Task Pool Workers; more than 1 picks the Parallel Executor", "<n>"),
        new("adapter", "The GPU; hardware by default in a native window, else software", "software|hardware"),
    ];

    private static readonly string[] StartFlagNames =
        ["mode", "without", "config", "scene", "assets", "seed", "executor", "threads", "adapter"];

    public static string Usage { get; } =
        "Usage: icicle-mcp <projectDir | Game.cs> [flags]\n" +
        "       icicle-mcp --url <endpoint> [projectDir | Game.cs] [flags]\n" +
        CliFlagParser.FormatUsage(Flags) + "\n";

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
            return await RunAsync(args, Console.In, Console.Out, Console.Error, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            sigTerm?.Dispose();
        }
    }

    public static async Task<int> RunAsync(
        string[] args,
        TextReader input,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (CliFlagParser.HasHelpFlag(args, allowShort: false))
        {
            await output.WriteAsync(Usage).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        McpOptions parsed;
        try
        {
            parsed = ParseArgs(args);
        }
        catch (IcicleError ex)
        {
            await error.WriteAsync($"{ex.Message}\n{Usage}").ConfigureAwait(false);
            await error.FlushAsync(cancellationToken).ConfigureAwait(false);
            return 2;
        }

        try
        {
            await using var handle = await McpServer.ServeAsync(
                parsed with { Input = input, Output = output },
                cancellationToken).ConfigureAwait(false);
            await handle.Closed.ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            var runErr = HeadlessRunner.ToRunError(ex);
            await error.WriteAsync($"{runErr.Message}\n").ConfigureAwait(false);
            await error.FlushAsync(cancellationToken).ConfigureAwait(false);
            return HeadlessRunner.ExitCodeOf(runErr.Kind);
        }
    }

    /// <summary>Parses CLI arguments into <see cref="McpOptions"/>; throws <c>icicle.invalid_input</c> on bad input.</summary>
    public static McpOptions ParseArgs(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var bag = CliFlagParser.ParseArgs(args, Flags);

        var url = bag.GetString("url");
        var readOnly = bag.GetBool("read-only");
        var timeoutMs = CliFlagParser.WholeNumber("timeout", bag.GetString("timeout"));
        TimeSpan? timeout = timeoutMs.HasValue ? TimeSpan.FromMilliseconds(timeoutMs.Value) : null;

        if (bag.Positionals.Count > 1)
            throw CliFlagParser.UsageError($"Unexpected arguments: {string.Join(' ', bag.Positionals.Skip(1))}.");

        var project = bag.Positionals.Count == 1 ? bag.Positionals[0] : null;
        if (project is null)
        {
            if (url is null)
                throw CliFlagParser.UsageError("Name the Project, or a running App's --url.");
            if (bag.HasAny(StartFlagNames))
                throw CliFlagParser.UsageError("App flags need the Project.");
            return new McpOptions
            {
                Url = url,
                ReadOnly = readOnly,
                Timeout = timeout,
            };
        }

        var threads = CliFlagParser.ParseThreads(bag.GetString("threads"));
        return new McpOptions
        {
            Project = project,
            Url = url,
            ReadOnly = readOnly,
            Timeout = timeout,
            App = new McpAppInputs
            {
                Mode = CliFlagParser.ParseMode(bag.GetString("mode")),
                Without = bag.GetList("without"),
                Configure = CliFlagParser.ParseConfigs(bag.GetList("config")),
                ScenePath = bag.GetString("scene"),
                AssetsDir = bag.GetString("assets"),
                Seed = CliFlagParser.ParseSeed(bag.GetString("seed")),
                ExecutorMode = CliFlagParser.ParseExecutorMode(bag.GetString("executor"), threads),
                Threads = threads,
                GpuAdapter = CliFlagParser.ParseAdapter(bag.GetString("adapter")),
            },
        };
    }
}
