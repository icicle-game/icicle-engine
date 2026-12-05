using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Host.Native;

namespace Icicle.Mcp;

/// <summary>CLI entry point for <c>icicle-mcp</c>.</summary>
public static partial class Program
{
    private readonly record struct FlagDoc(string Label, string Help);

    private static readonly FlagDoc[] FlagDocs =
    [
        new("--url <endpoint>", "A running App's endpoint; auto or auto/<appId> reads it from the Project's .icicle/endpoint.json"),
        new("--read-only", "Refuses write and control methods"),
        new("--timeout <ms>", "How long to wait for each answer"),
        new("--mode edit|play", "Runs Simulation Systems in play only"),
        new("--without <plugin> ...", "Leaves a Plugin out"),
        new("--config <plugin>=<JSON object> ...", "A Plugin's config"),
        new("--scene <file>", "A Scene file from the Project root, or the working directory for a Game module; the start Scene by default"),
        new("--assets <dir>", "The directory of the assets, from the working directory; the Project's by default"),
        new("--seed <n>", "The random seed; 0 by default"),
        new("--executor <executor>", "auto, single, parallel or <module>#<export>, the module from the working directory"),
        new("--threads <n>", "Task Pool Workers; more than 1 picks the Parallel Executor"),
        new("--adapter software|hardware", "The GPU; hardware by default in a native window, else software"),
    ];

    public static string Usage { get; } = BuildUsage();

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

        if (HasHelpFlag(args))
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

        string? url = null;
        var readOnly = false;
        string? timeoutText = null;
        string? modeText = null;
        List<string>? without = null;
        List<string>? configTexts = null;
        string? scene = null;
        string? assets = null;
        string? seedText = null;
        string? executorText = null;
        string? threadsText = null;
        string? adapterText = null;
        var hasStartFlags = false;
        var positionals = new List<string>(2);
        var afterTerminator = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (afterTerminator || !arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (!afterTerminator && arg.Length > 1 && arg[0] == '-')
                    throw UsageError($"Unknown option '{arg}'.");
                positionals.Add(arg);
                continue;
            }

            if (arg == "--")
            {
                afterTerminator = true;
                continue;
            }

            var eq = arg.IndexOf('=', StringComparison.Ordinal);
            var name = eq >= 0 ? arg[2..eq] : arg[2..];
            var inlineValue = eq >= 0 ? arg[(eq + 1)..] : null;

            string TakeValue()
            {
                if (inlineValue is not null)
                    return inlineValue;
                if (i + 1 >= args.Count)
                    throw UsageError($"Option '--{name}' argument missing.");
                return args[++i];
            }

            switch (name)
            {
                case "url":
                    url = TakeValue();
                    break;
                case "read-only":
                    if (inlineValue is not null)
                        throw UsageError("Option '--read-only' does not take a value.");
                    readOnly = true;
                    break;
                case "timeout":
                    timeoutText = TakeValue();
                    break;
                case "mode":
                    modeText = TakeValue();
                    hasStartFlags = true;
                    break;
                case "without":
                    (without ??= []).Add(TakeValue());
                    hasStartFlags = true;
                    break;
                case "config":
                    (configTexts ??= []).Add(TakeValue());
                    hasStartFlags = true;
                    break;
                case "scene":
                    scene = TakeValue();
                    hasStartFlags = true;
                    break;
                case "assets":
                    assets = TakeValue();
                    hasStartFlags = true;
                    break;
                case "seed":
                    seedText = TakeValue();
                    hasStartFlags = true;
                    break;
                case "executor":
                    executorText = TakeValue();
                    hasStartFlags = true;
                    break;
                case "threads":
                    threadsText = TakeValue();
                    hasStartFlags = true;
                    break;
                case "adapter":
                    adapterText = TakeValue();
                    hasStartFlags = true;
                    break;
                default:
                    throw UsageError($"Unknown option '--{name}'.");
            }
        }

        var timeoutMs = ParseWholeInt64("timeout", timeoutText);
        TimeSpan? timeout = timeoutMs.HasValue ? TimeSpan.FromMilliseconds(timeoutMs.Value) : null;

        if (positionals.Count > 1)
            throw UsageError($"Unexpected arguments: {string.Join(' ', positionals.Skip(1))}.");

        var project = positionals.Count == 1 ? positionals[0] : null;
        if (project is null)
        {
            if (url is null)
                throw UsageError("Name the Project, or a running App's --url.");
            if (hasStartFlags)
                throw UsageError("App flags need the Project.");
            return new McpOptions
            {
                Url = url,
                ReadOnly = readOnly,
                Timeout = timeout,
            };
        }

        var app = ParseAppInputs(modeText, without, configTexts, scene, assets, seedText, executorText, threadsText, adapterText);
        return new McpOptions
        {
            Project = project,
            Url = url,
            ReadOnly = readOnly,
            Timeout = timeout,
            App = app,
        };
    }

    private static McpAppInputs ParseAppInputs(
        string? modeText,
        List<string>? without,
        List<string>? configTexts,
        string? scene,
        string? assets,
        string? seedText,
        string? executorText,
        string? threadsText,
        string? adapterText)
    {
        AppMode? mode = modeText switch
        {
            null => null,
            "edit" => AppMode.Edit,
            "play" => AppMode.Play,
            _ => throw UsageError($"--mode must be one of edit, play, not \"{modeText}\"."),
        };

        var configure = ParseConfigs(configTexts);

        uint? seed = null;
        if (seedText is not null)
        {
            var rawSeed = ParseWholeInt64("seed", seedText)!.Value;
            if (rawSeed > uint.MaxValue)
                throw UsageError($"--seed must be a whole number, not \"{seedText}\".");
            seed = (uint)rawSeed;
        }

        int? threads = null;
        if (threadsText is not null)
        {
            var rawThreads = ParseWholeInt64("threads", threadsText)!.Value;
            if (rawThreads == 0)
                throw UsageError("--threads must be at least 1.");
            if (rawThreads > int.MaxValue)
                throw UsageError($"--threads must be a whole number, not \"{threadsText}\".");
            threads = (int)rawThreads;
        }

        ExecutorMode? executorMode = null;
        string? customExecutor = null;
        if (executorText is not null)
        {
            switch (executorText)
            {
                case "auto": executorMode = ExecutorMode.Auto; break;
                case "single": executorMode = ExecutorMode.Single; break;
                case "parallel": executorMode = ExecutorMode.Parallel; break;
                default:
                    var match = CustomExecutorRegex().Match(executorText);
                    if (!match.Success)
                        throw UsageError($"--executor must be auto, single, parallel or <module>#<export>, not \"{executorText}\".");
                    customExecutor = executorText;
                    break;
            }
        }
        else if (threads is > 1)
        {
            executorMode = ExecutorMode.Parallel;
        }

        GpuAdapterPreference? adapter = adapterText switch
        {
            null => null,
            "software" => GpuAdapterPreference.Software,
            "hardware" => GpuAdapterPreference.Hardware,
            _ => throw UsageError($"--adapter must be one of software, hardware, not \"{adapterText}\"."),
        };

        return new McpAppInputs
        {
            Mode = mode,
            Without = without,
            Configure = configure,
            ScenePath = scene,
            AssetsDir = assets,
            Seed = seed,
            ExecutorMode = executorMode,
            CustomExecutor = customExecutor,
            Threads = threads,
            GpuAdapter = adapter,
        };
    }

    private static Dictionary<string, JsonObject>? ParseConfigs(List<string>? texts)
    {
        if (texts is null)
            return null;

        var map = new Dictionary<string, JsonObject>(texts.Count, StringComparer.Ordinal);
        foreach (var text in texts)
        {
            var at = text.IndexOf('=', StringComparison.Ordinal);
            JsonObject? config = null;
            if (at > 0)
            {
                try
                {
                    config = JsonNode.Parse(text[(at + 1)..]) as JsonObject;
                }
                catch (JsonException)
                {
                    config = null;
                }
            }
            if (config is null)
                throw UsageError($"--config takes <plugin>=<JSON object>, not \"{text}\".");
            map[text[..at]] = config;
        }
        return map;
    }

    private static long? ParseWholeInt64(string flag, string? text)
    {
        if (text is null)
            return null;
        if (!WholeNumberRegex().IsMatch(text) ||
            !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            throw UsageError($"--{flag} must be a whole number, not \"{text}\".");
        }
        return value;
    }

    private static bool HasHelpFlag(IReadOnlyList<string> args)
    {
        foreach (var arg in args)
        {
            if (arg == "--")
                return false;
            if (arg == "--help")
                return true;
        }
        return false;
    }

    private static IcicleError UsageError(string message) =>
        new(IcicleErrorCodes.InvalidInput, message);

    private static string BuildUsage()
    {
        var width = FlagDocs.Max(static f => f.Label.Length) + 2;
        var sb = new StringBuilder();
        sb.Append("Usage: icicle-mcp <projectDir | Game.cs> [flags]\n");
        sb.Append("       icicle-mcp --url <endpoint> [projectDir | Game.cs] [flags]\n");
        foreach (var doc in FlagDocs)
        {
            sb.Append("  ");
            sb.Append(doc.Label.PadRight(width));
            sb.Append(doc.Help);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex WholeNumberRegex();

    [GeneratedRegex(@"^[^#]+#[^#]+$")]
    private static partial Regex CustomExecutorRegex();
}
