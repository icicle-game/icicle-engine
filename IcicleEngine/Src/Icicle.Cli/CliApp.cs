using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Cli.Mcp;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;

namespace Icicle.Cli;

/// <summary>Standard streams supplied to <see cref="CliApp"/> commands (injectable for testing).</summary>
public sealed record CliIo(TextWriter Stdout, TextWriter Stderr, TextReader? Stdin = null)
{
    public TextReader EffectiveStdin => Stdin ?? TextReader.Null;
}

/// <summary>Extension seam for mounting <c>icicle editor</c> and <c>icicle editor-shot</c>.</summary>
public interface IEditorCommandRunner
{
    Task<int> RunEditorAsync(EditorLaunch launch, CliIo io, CancellationToken cancellationToken = default);
    Task<int> RunEditorShotAsync(EditorShotLaunch launch, CliIo io, CancellationToken cancellationToken = default);
}

/// <summary>Optional dependency overrides for <see cref="CliApp"/> (tests, editor integration, custom hosts).</summary>
public sealed record CliAppOptions
{
    public IEditorCommandRunner? EditorRunner { get; init; }
    public string? ConfigDir { get; init; }
    public string? RepoRoot { get; init; }
    public string? NativeBuildDir { get; init; }
    public PublishProcessRunner? ProcessRunner { get; init; }
    public HttpClient? HttpClient { get; init; }
    public IDesktopNativeAddon? DesktopAddon { get; init; }
    public IGpu? Gpu { get; init; }
    /// <summary>The engine Plugins every App a command opens can have.</summary>
    public EnginePlugins Engine { get; init; } = CliEnginePlugins.Default;
    /// <summary>Optional override host wrapper; defaults to passing <see cref="NativeHost"/> directly.</summary>
    public Func<NativeHost, IHost>? WrapHost { get; init; }

    /// <summary>Adds what every Game App a command opens gets: the engine Plugins, the GPU and the host wrapper.</summary>
    internal AppLaunchInputs Equip(AppLaunchInputs launch) =>
        launch with { Engine = Engine, WrapHost = WrapHost, Gpu = Gpu };
}

/// <summary>Command dispatcher implementing the <c>icicle</c> CLI.</summary>
public static class CliApp
{
    private const string DefaultRpcUrl = "http://127.0.0.1:15710/__icicle/rpc";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record CommandDef(
        string Name,
        string ArgsUsage,
        string Summary,
        IReadOnlyList<FlagSpec>? Flags,
        Func<IReadOnlyList<string>, CliIo, CliAppOptions, CancellationToken, Task<int>> Handler);

    private static readonly CommandDef[] CommandList =
    [
        new("run", "<Game.cs | projectDir> [flags]", "Runs a Game headless and prints its Run Result.", Launch.RunFlags, RunCommandAsync),
        new("serve", "<Game.cs | projectDir> [flags]", "Serves a Game's Inspection Protocol over stdio, or HTTP with --http; it starts paused.", Launch.ServeFlags, ServeCommandAsync),
        new("rpc", "<method> [params JSON] [flags]", "Calls one method of a served App.", Launch.RpcFlags, RpcCommandAsync),
        new("schema", "<Game.cs | projectDir> [flags]", "Prints a Game's Registry, Scene, and RPC schemas.", Launch.SchemaFlags, SchemaCommandAsync),
        new("diff", "<a.json | dirA> <b.json | dirB>", "Names the first frame two --hash-every Run Results or run output directories part at.", null, DiffCommandAsync),
        new("bake", "[projectDir] [flags]", "Bakes a Project's Assets for release.", Launch.BakeFlags, BakeCommandAsync),
        new("publish", "[projectDir] [flags]", "Publishes a desktop or web bundle, or exports an Android or iOS project.", Launch.PublishFlags, PublishCommandAsync),
        new("patch", "[projectDir] [flags]", "Generates an incremental merged .icpak patch against a base release.", Launch.PatchFlags, PatchCommandAsync),
        new("preview", "[dir] [flags]", "Serves a published Web bundle over HTTP with COOP/COEP headers for SharedArrayBuffer.", Launch.PreviewFlags, PreviewCommandAsync),
        new("relay", "[flags]", "Brings the players of a Game together who play it over a network. Behind a web server that does TLS, it serves a Web Game too.", Launch.RelayFlags, RelayCommandAsync),
        new("ids", "[projectDir] [--list | --check | --fix]", "Gives each file of a Project an Asset Id, and refers by it where a file refers by path.", Launch.IdsFlags, IdsCommandAsync),
        new("new", "<dir> [flags]", "Creates a Project from a Project Template.", Launch.NewFlags, NewCommandAsync),
        new("desktop", "<Game.cs | projectDir> [flags]", "Runs a Game in a native window.", Launch.DesktopFlags, DesktopCommandAsync),
        new("editor", "[projectDir | Game.cs] [flags]", "Opens the Editor, main in Edit Mode, on the Start Screen without a Project.\nInput methods work on X11 only: not on native Wayland, Windows or macOS.", Launch.EditorFlags, EditorCommandAsync),
        new("editor-shot", "<projectDir> | --demo --out <dir> [flags]", "Runs main and the Editor App headlessly, sets each named state via RPC, and writes screenshots to --out.", Launch.EditorShotFlags, EditorShotCommandAsync),
        new("theme", "list [--json] | check <id | file.toml> [--json] | init <id> [flags]", "Lists, checks, or creates Themes.", Launch.ThemeFlags, ThemeCommandAsync),
        new("bench", "[Game.cs | projectDir] [flags]", "Runs micro-benchmarks and/or end-to-end Project stress benchmarks and emits JSON/Markdown reports.", Launch.BenchFlags, BenchCommandAsync),
        new("mcp", "<projectDir | Game.cs> [flags]", "Serves the Model Context Protocol (MCP) over stdio, starting a headless App or attaching via --url <endpoint> [projectDir | Game.cs].", McpCli.Flags, McpCommandAsync),
    ];

    private static readonly Dictionary<string, CommandDef> Commands =
        CommandList.ToDictionary(static c => c.Name, StringComparer.Ordinal);

    public static string VersionString()
    {
        var asm = typeof(CliApp).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    public static string TopLevelHelp()
    {
        var sb = new StringBuilder();
        foreach (var cmd in CommandList)
        {
            sb.Append($"icicle {cmd.Name} {cmd.ArgsUsage}\n");
            foreach (var line in cmd.Summary.Split('\n'))
                sb.Append($"  {line}\n");
        }
        return sb.ToString();
    }

    private static string CommandUsage(CommandDef cmd)
    {
        var sb = new StringBuilder();
        sb.Append($"Usage: icicle {cmd.Name} {cmd.ArgsUsage}\n");
        sb.Append($"{cmd.Summary}\n");
        if (cmd.Flags is { Count: > 0 })
        {
            sb.Append(CliFlagParser.FormatUsage(cmd.Flags));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Convenience overload accepting separate <see cref="TextWriter"/> instances.</summary>
    public static Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter stdout,
        TextWriter stderr,
        TextReader? stdin = null,
        CliAppOptions? options = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(args, new CliIo(stdout, stderr, stdin), options, cancellationToken);

    /// <summary>Executes one <c>icicle</c> command and returns its exit code without throwing.</summary>
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(io);
        var opts = options ?? new CliAppOptions();
        var name = args.Count > 0 ? args[0] : "editor";
        var rest = args.Count > 1 ? args.Skip(1).ToArray() : Array.Empty<string>();

        try
        {
            if (name is "--help" or "-h")
            {
                await io.Stdout.WriteAsync(TopLevelHelp()).ConfigureAwait(false);
                await io.Stdout.FlushAsync(cancellationToken).ConfigureAwait(false);
                return 0;
            }
            if (name is "--version" or "-v")
            {
                await io.Stdout.WriteLineAsync($"icicle {VersionString()}").ConfigureAwait(false);
                await io.Stdout.FlushAsync(cancellationToken).ConfigureAwait(false);
                return 0;
            }

            if (!Commands.TryGetValue(name, out var cmd))
            {
                var allNames = CommandList.Select(static c => c.Name).ToArray();
                throw CliFlagParser.UsageError($"Unknown command \"{name}\"; use {CliFlagParser.OrList(allNames)}.");
            }

            if (CliFlagParser.HasHelpFlag(rest))
            {
                await io.Stdout.WriteAsync(CommandUsage(cmd)).ConfigureAwait(false);
                await io.Stdout.FlushAsync(cancellationToken).ConfigureAwait(false);
                return 0;
            }

            var exitCode = await cmd.Handler(rest, io, opts, cancellationToken).ConfigureAwait(false);
            await io.Stdout.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            await io.Stderr.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return exitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            var (exitCode, json) = HeadlessRunner.FormatCliError(ex);
            await io.Stdout.WriteAsync(json).ConfigureAwait(false);
            await io.Stdout.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return exitCode;
        }
    }

    private static async Task<int> RunCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var parsed = Launch.ParseRun(args);
        StreamWriter? logWriter = null;
        try
        {
            if (parsed.LogFile is not null)
            {
                var logFull = Path.GetFullPath(parsed.LogFile);
                var dir = Path.GetDirectoryName(logFull);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                logWriter = new StreamWriter(logFull, append: false, Utf8NoBom);
            }

            var launch = opts.Equip(parsed.Players[0].Launch);
            var log = TextWriter.Synchronized(logWriter ?? io.Stderr);
            RunOptions[] players = [.. parsed.Players.Select(player => player with { Launch = launch, Log = log })];
            var results = players.Length > 1 ? await HeadlessRunner.RunTogetherAsync(players, ct).ConfigureAwait(false) : [await HeadlessRunner.RunHeadlessAsync(players[0], ct).ConfigureAwait(false)];
            var exitCode = results.Max(static result => result.ExitCode);
            var report = results is [var only] ? HeadlessRunner.RunResultToJson(only) : new JsonObject
            {
                ["ok"] = exitCode == 0,
                ["exitCode"] = exitCode,
                ["players"] = new JsonArray([.. results.Select(static result => (JsonNode)HeadlessRunner.RunResultToJson(result))]),
            };
            var json = $"{JsonUtil.ToCompactJson(report)}\n";
            if (parsed.ReportFile is not null)
            {
                await AtomicFile.WriteWholeAsync(
                    Path.GetFullPath(parsed.ReportFile),
                    Utf8NoBom.GetBytes(json),
                    ct).ConfigureAwait(false);
            }
            await io.Stdout.WriteAsync(json).ConfigureAwait(false);
            return exitCode;
        }
        finally
        {
            if (logWriter is not null)
                await logWriter.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<int> ServeCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var parsed = Launch.ParseServe(args);
        await using var serving = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            Launch = opts.Equip(parsed.App),
            ReadOnly = parsed.ReadOnly,
        }, cancellationToken: ct).ConfigureAwait(false);

        if (parsed.Http is null)
            await serving.ServeStdioLinesAsync(io.EffectiveStdin, io.Stdout, ct).ConfigureAwait(false);
        else
            await ServeHttpUntilClosedAsync(serving, parsed.Http, io, ct).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Serves over HTTP, names the address on stderr, and returns once the server closes or the command is cancelled.</summary>
    internal static async Task ServeHttpUntilClosedAsync(InProcessServing serving, HttpServeOptions http, CliIo io, CancellationToken ct)
    {
        var server = await serving.ServeHttpAsync(http, ct).ConfigureAwait(false);
        await WriteServingInfoAsync(io.Stderr, "Serving at", server.Url).ConfigureAwait(false);
        await WaitForCancellationOrCloseAsync(server.Closed, ct).ConfigureAwait(false);
    }

    private static async Task<int> RpcCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var bag = CliFlagParser.ParseArgs(args, Launch.RpcFlags);
        if (bag.Positionals.Count == 0)
            throw CliFlagParser.UsageError("Name the method, as in `icicle rpc app.info`.");
        if (bag.Positionals.Count > 2)
            throw CliFlagParser.UsageError($"Unexpected arguments: {string.Join(' ', bag.Positionals.Skip(2))}.");

        var method = bag.Positionals[0];
        var fromStdin = bag.GetBool("stdin");
        if (fromStdin && bag.Positionals.Count > 1)
            throw CliFlagParser.UsageError("Give params JSON either as an argument or via --stdin, not both.");

        string paramsJson;
        if (fromStdin)
        {
            var raw = await io.EffectiveStdin.ReadToEndAsync(ct).ConfigureAwait(false);
            paramsJson = string.IsNullOrWhiteSpace(raw) ? "{}" : raw;
        }
        else
        {
            paramsJson = bag.Positionals.Count == 2 ? bag.Positionals[1] : "{}";
        }

        JsonNode? parsedParams;
        try
        {
            parsedParams = JsonNode.Parse(paramsJson);
        }
        catch (JsonException ex)
        {
            throw CliFlagParser.UsageError($"The params are not JSON: {ex.Message}");
        }

        if (parsedParams is not JsonObject paramsObj)
            throw CliFlagParser.UsageError("The params must be a JSON object.");

        var timeoutMs = CliFlagParser.WholeNumber("timeout", bag.GetString("timeout"));
        TimeSpan? timeout = timeoutMs.HasValue ? TimeSpan.FromMilliseconds(timeoutMs.Value) : null;
        var url = bag.GetString("url", DefaultRpcUrl)!;
        var project = bag.GetString("project", ".")!;

        var send = HttpRpcClient.ConnectHttp(url, new HttpRpcClientOptions(
            Project: project,
            HttpClient: opts.HttpClient));
        var client = new ProtocolClient(send, timeout);
        var result = await client.CallAsync(method, paramsObj, ct).ConfigureAwait(false);
        await io.Stdout.WriteLineAsync(result is null ? "null" : JsonUtil.ToCompactJson(result)).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> SchemaCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var bag = CliFlagParser.ParseArgs(args, Launch.SchemaFlags);
        var launch = opts.Equip(LaunchFlags.ParseStart(bag, Launch.GameOf(bag.Positionals)));
        var outFile = bag.GetString("out");

        await using var built = await OpenedLaunch.BuildAsync(launch, ct).ConfigureAwait(false);
        var app = built.App;
        var handler = app.Inspection.CreateHandler(new InspectionServeOptions(ReadOnly: true));
        var client = new ProtocolClient(handler);
        var registry = await client.CallAsync("registry.schema", null, ct).ConfigureAwait(false);
        var scene = await client.CallAsync("scene.schema", null, ct).ConfigureAwait(false);
        var rpc = await client.CallAsync("rpc.discover", null, ct).ConfigureAwait(false);

        var payload = new JsonObject
        {
            ["registry"] = registry?.DeepClone(),
            ["scene"] = scene?.DeepClone(),
            ["rpc"] = rpc?.DeepClone(),
        };
        var json = $"{JsonUtil.ToCompactJson(payload)}\n";
        if (outFile is not null)
        {
            await AtomicFile.WriteWholeAsync(Path.GetFullPath(outFile), Utf8NoBom.GetBytes(json), ct).ConfigureAwait(false);
        }
        else
        {
            await io.Stdout.WriteAsync(json).ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> DiffCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var bag = CliFlagParser.ParseArgs(args, []);
        if (bag.Positionals.Count != 2)
        {
            throw CliFlagParser.UsageError(
                "Name two Run Results made with --hash-every (or two run output directories), as in `icicle diff a.json b.json`.");
        }

        var a = bag.Positionals[0];
        var b = bag.Positionals[1];
        var wrapHost = opts.WrapHost;

        if (Directory.Exists(a) && Directory.Exists(b))
            return await DiffDirectoriesAsync(a, b, opts.Engine, wrapHost, io, ct).ConfigureAwait(false);

        var divergence = await HeadlessRunner.DiffRunFilesAsync(a, b, opts.Engine, wrapHost, ct).ConfigureAwait(false);
        var exitCode = divergence.Frame is null ? 0 : 1;
        var obj = new JsonObject
        {
            ["ok"] = exitCode == 0,
            ["exitCode"] = exitCode,
            ["frame"] = divergence.Frame,
            ["differences"] = WorldDifferencesToJson(divergence.Differences),
        };
        if (divergence.Note is not null) obj["note"] = divergence.Note;
        await io.Stdout.WriteLineAsync(JsonUtil.ToCompactJson(obj)).ConfigureAwait(false);
        return exitCode;
    }

    private static async Task<int> DiffDirectoriesAsync(
        string dirA,
        string dirB,
        EnginePlugins engine,
        Func<NativeHost, IHost>? wrapHost,
        CliIo io,
        CancellationToken ct)
    {
        var fullA = Path.GetFullPath(dirA);
        var fullB = Path.GetFullPath(dirB);
        var reportA = Path.Combine(fullA, "report.json");
        var reportB = Path.Combine(fullB, "report.json");

        var divergence = new RunDivergence(null, []);
        if (File.Exists(reportA) && File.Exists(reportB))
        {
            divergence = await HeadlessRunner.DiffRunFilesAsync(reportA, reportB, engine, wrapHost, ct).ConfigureAwait(false);
        }
        else if (File.Exists(reportA) != File.Exists(reportB))
        {
            throw CliFlagParser.UsageError("Only one of the two run directories contains report.json.");
        }

        var pngsA = ListRelativePngs(fullA);
        var pngsB = ListRelativePngs(fullB);
        var allShots = pngsA.Union(pngsB, StringComparer.Ordinal).OrderBy(static s => s, StringComparer.Ordinal).ToArray();
        var shotDiffs = new JsonArray();
        var shotMismatch = false;

        foreach (var rel in allShots)
        {
            var inA = pngsA.Contains(rel);
            var inB = pngsB.Contains(rel);
            if (!inA || !inB)
            {
                shotMismatch = true;
                shotDiffs.Add((JsonNode?)new JsonObject
                {
                    ["path"] = rel,
                    ["status"] = inA ? "missing_in_second" : "missing_in_first",
                });
                continue;
            }

            var bytesA = await File.ReadAllBytesAsync(Path.Combine(fullA, rel), ct).ConfigureAwait(false);
            var bytesB = await File.ReadAllBytesAsync(Path.Combine(fullB, rel), ct).ConfigureAwait(false);
            var cmp = GoldenCompare.CompareImages(PngCodec.Decode(bytesB, verifyCrc: true), PngCodec.Decode(bytesA, verifyCrc: true));
            if (!cmp.Match)
                shotMismatch = true;
            shotDiffs.Add((JsonNode?)new JsonObject
            {
                ["path"] = rel,
                ["status"] = cmp.Match ? "match" : "mismatch",
                ["diffRatio"] = cmp.DiffRatio,
                ["maxDelta"] = cmp.MaxDelta,
            });
        }

        var ok = divergence.Frame is null && !shotMismatch;
        var exitCode = ok ? 0 : 1;
        var obj = new JsonObject
        {
            ["ok"] = ok,
            ["exitCode"] = exitCode,
            ["frame"] = divergence.Frame,
            ["differences"] = WorldDifferencesToJson(divergence.Differences),
            ["shots"] = shotDiffs,
        };
        if (divergence.Note is not null) obj["note"] = divergence.Note;
        await io.Stdout.WriteLineAsync(JsonUtil.ToCompactJson(obj)).ConfigureAwait(false);
        return exitCode;
    }

    private static HashSet<string> ListRelativePngs(string root)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*.png", SearchOption.AllDirectories))
            set.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
        return set;
    }

    private static JsonNode? WorldDifferencesToJson(IReadOnlyList<WorldDifference>? diffs)
    {
        if (diffs is null) return null;
        var arr = new JsonArray();
        foreach (var d in diffs)
        {
            arr.Add((JsonNode?)new JsonObject
            {
                ["path"] = d.Path,
                ["before"] = d.Before?.DeepClone(),
                ["after"] = d.After?.DeepClone(),
            });
        }
        return arr;
    }

    private static async Task<int> BakeCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var bag = CliFlagParser.ParseArgs(args, Launch.BakeFlags);
        var dir = Launch.ProjectDirOf(bag.Positionals) ?? ".";
        var outDir = bag.GetString("out") ?? Path.Combine(dir, "dist");
        var buildTimestamp = ParseOptionalTimestamp(bag.GetString("timestamp"));
        var result = await ProjectBaker.BakeAsync(dir, outDir, opts.Engine, cancellationToken: ct, buildTimestamp: buildTimestamp).ConfigureAwait(false);
        if (result.Problems.Count > 0)
        {
            foreach (var p in result.Problems)
                await io.Stderr.WriteLineAsync(p).ConfigureAwait(false);
            return 1;
        }

        await io.Stdout.WriteLineAsync($"Packaged {result.Assets} Assets into {result.PackPath}.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> PublishCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var bag = CliFlagParser.ParseArgs(args, Launch.PublishFlags);
        var targetText = bag.GetString("target", "desktop")!;
        PublishTarget target = targetText switch
        {
            "desktop" => PublishTarget.Desktop,
            "web" => PublishTarget.Web,
            "android" => PublishTarget.Android,
            "ios" => PublishTarget.Ios,
            _ => throw CliFlagParser.UsageError($"Unknown publish target \"{targetText}\"; use desktop or web for bundles, android or ios for native projects."),
        };

        if (target is PublishTarget.Android or PublishTarget.Ios && bag.GetString("profile") is not null)
            throw CliFlagParser.UsageError("Mobile targets export a native project. Omit --profile.");
        var profileText = CliFlagParser.OneOf("profile", bag.GetString("profile"), ["aot", "split"]);
        var profile = profileText switch
        {
            "split" => PublishProfile.Split,
            "aot" or null => PublishProfile.Aot,
            _ => throw CliFlagParser.UsageError($"Unknown publish profile \"{profileText}\"; use aot or split."),
        };
        var rid = bag.GetString("rid");

        var dir = Launch.ProjectDirOf(bag.Positionals) ?? ".";
        var outDir = bag.GetString("out") ?? Path.Combine(dir, "release");
        var buildTimestamp = ParseOptionalTimestamp(bag.GetString("timestamp"));
        // A script that reads what the command prints gets no bar.
        using var bar = ReferenceEquals(io.Stderr, Console.Error) && !Console.IsErrorRedirected ? new PublishBar(io.Stderr) : null;
        var result = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = dir,
            Target = target,
            OutDir = outDir,
            Name = bag.GetString("name"),
            BuildTimestamp = buildTimestamp,
            Bake = !bag.GetBool("no-bake"),
            Profile = profile,
            RuntimeIdentifier = rid,
            WasmThreads = bag.GetBool("wasm-threads"),
            IncludeFonts = bag.GetBool("include-fonts"),
            DevConsole = bag.GetBool("dev-console"),
            CrashRecordings = !bag.GetBool("no-crash-recordings"),
            Splash = !bag.GetBool("no-splash"),
            Progress = bar,
            RepoRoot = opts.RepoRoot,
            NativeBuildDir = opts.NativeBuildDir,
            Engine = opts.Engine,
            RunProcess = opts.ProcessRunner,
        }, ct).ConfigureAwait(false);
        bar?.Dispose();

        await io.Stdout.WriteLineAsync(JsonUtil.ToCompactJson(result.ToJson())).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> PatchCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var bag = CliFlagParser.ParseArgs(args, Launch.PatchFlags);
        var basePath = bag.GetString("base");
        var outPath = bag.GetString("out") ?? throw CliFlagParser.UsageError("Missing required flag --out <dir|pack.icpak>.");
        var includeAssets = bag.GetList("asset");
        var includeAssemblies = bag.GetList("assembly");
        var deleteEntries = bag.GetList("delete");
        var buildTimestamp = ParseOptionalTimestamp(bag.GetString("timestamp"));

        var dir = Launch.ProjectDirOf(bag.Positionals) ?? ".";
        var result = await Patch.BuildPatchAsync(new BuildPatchOptions
        {
            ProjectDir = dir,
            BasePath = basePath,
            OutPath = outPath,
            BuildTimestamp = buildTimestamp,
            Name = bag.GetString("name"),
            IncludeAssets = includeAssets,
            IncludeAssemblies = includeAssemblies,
            DeleteEntries = deleteEntries,
            AssetsOnly = bag.GetBool("assets-only"),
            IncludeFonts = bag.GetBool("include-fonts"),
            RepoRoot = opts.RepoRoot,
            Engine = opts.Engine,
            RunProcess = opts.ProcessRunner,
        }, ct).ConfigureAwait(false);

        await io.Stdout.WriteLineAsync(JsonUtil.ToCompactJson(result.ToJson())).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> PreviewCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        _ = opts;
        var bag = CliFlagParser.ParseArgs(args, Launch.PreviewFlags);
        var dir = Launch.ProjectDirOf(bag.Positionals) ?? ".";
        var port = CliFlagParser.WholeInt32("port", bag.GetString("port")) ?? 4173;
        var host = bag.GetString("host", "127.0.0.1")!;

        await using var server = await PreviewServer.StartAsync(new PreviewServerOptions(dir, host, port), ct).ConfigureAwait(false);
        await WriteServingInfoAsync(io.Stderr, "Previewing at", server.Url).ConfigureAwait(false);
        await WaitForCancellationOrCloseAsync(server.Closed, ct).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RelayCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        _ = opts;
        var bag = CliFlagParser.ParseArgs(args, Launch.RelayFlags);
        if (bag.Positionals.Count > 0)
            throw CliFlagParser.UsageError($"Unexpected arguments: {string.Join(' ', bag.Positionals)}.");
        var port = CliFlagParser.WholeInt32("port", bag.GetString("port")) ?? 7777;
        if (port > IPEndPoint.MaxPort)
            throw CliFlagParser.UsageError($"--port is at most {IPEndPoint.MaxPort}, not {port}.");
        if (!IPAddress.TryParse(bag.GetString("host", "127.0.0.1"), out var address))
            throw CliFlagParser.UsageError($"--host takes an address of this computer, such as 127.0.0.1 or 0.0.0.0, not \"{bag.GetString("host")}\".");

        void Say(string level, string text) => io.Stderr.WriteLine(JsonUtil.ToCompactJson(new JsonObject { ["level"] = level, ["source"] = "relay", ["msg"] = text }));
        await using var server = new RelayServer(address, port, fault => Say("error", fault));
        await WriteServingInfoAsync(
            io.Stderr,
            IPAddress.IsLoopback(address) ? "Only this computer reaches the relay, for --host names no other address. It listens at" : "Whoever reaches this computer reaches the relay. It listens at",
            $"ws://{server.Address}").ConfigureAwait(false);
        // What is said does not grow with what others do.
        for (var said = (Rooms: 0, Guests: 0); !ct.IsCancellationRequested && !server.Ended.IsCompleted;)
        {
            if (server.Count is var now && now != said) Say("info", $"Rooms: {now.Rooms}, players: {now.Guests}");
            said = now;
            await WaitForCancellationOrCloseAsync(Task.WhenAny(server.Ended, Task.Delay(5000, ct)), ct).ConfigureAwait(false);
        }
        if (server.Ended.IsFaulted) await server.Ended.ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> IdsCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var bag = CliFlagParser.ParseArgs(args, Launch.IdsFlags);
        var dir = Launch.ProjectDirOf(bag.Positionals) ?? ".";
        var isList = bag.GetBool("list");
        var isCheck = bag.GetBool("check");
        var isFix = bag.GetBool("fix");
        var selected = (isList ? 1 : 0) + (isCheck ? 1 : 0) + (isFix ? 1 : 0);
        if (selected > 1)
            throw CliFlagParser.UsageError("Give one of --list, --check and --fix.");

        if (isList)
        {
            var items = await ProjectIds.ListAssetIdsAsync(dir, engine: opts.Engine, cancellationToken: ct).ConfigureAwait(false);
            foreach (var (id, path) in items)
                await io.Stdout.WriteLineAsync($"{id} {path}").ConfigureAwait(false);
            return 0;
        }

        if (isCheck)
        {
            var problems = await ProjectIds.CheckProjectIdsAsync(dir, engine: opts.Engine, cancellationToken: ct).ConfigureAwait(false);
            foreach (var p in problems)
                await io.Stderr.WriteLineAsync(p).ConfigureAwait(false);
            return problems.Count > 0 ? 1 : 0;
        }

        var assigned = await ProjectIds.AssignProjectIdsAsync(dir, fix: isFix, engine: opts.Engine, cancellationToken: ct).ConfigureAwait(false);
        foreach (var line in assigned.Changes)
            await io.Stdout.WriteLineAsync(line).ConfigureAwait(false);
        foreach (var line in assigned.Problems)
            await io.Stderr.WriteLineAsync(line).ConfigureAwait(false);
        return assigned.Problems.Count > 0 ? 1 : 0;
    }

    private static async Task<int> NewCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var bag = CliFlagParser.ParseArgs(args, Launch.NewFlags);
        var given = Launch.ProjectDirOf(bag.Positionals);
        if (string.IsNullOrEmpty(given))
            throw CliFlagParser.UsageError("Name the new Project's directory, as in `icicle new my-game`.");

        var (template, example) = (bag.GetString("template"), bag.GetString("example"));
        if (template is not null && example is not null)
            throw CliFlagParser.UsageError("Use --template or --example, not both.");
        var name = example ?? template ?? "3d";
        var root = CliProjectSession.OfferedRoot(opts.RepoRoot);
        if (CliProjectSession.FindOffered(root, name, example is not null) is not { } from)
        {
            if (CliProjectSession.FindOffered(root, name, example is null) is { } other)
                throw CliFlagParser.UsageError($"\"{name}\" is {(other.IsExample ? "an example" : "a template")}; use --{other.Kind} {other.Slug}.");
            string[] available = [.. CliProjectSession.OfferedUnder(root).Where(p => p.IsExample == example is not null).Select(static p => p.Slug)];
            var near = RegistryRules.Closest(name, available);
            throw CliFlagParser.UsageError($"Unknown {(example is null ? "template" : "example")} \"{name}\"; use {CliFlagParser.OrList(near.Count > 0 ? near : available)}.");
        }

        var copied = await CliProjectSession.CopyOfferedAsync(root!, from, given, ct).ConfigureAwait(false);
        if (!copied.IsOk) throw CliFlagParser.UsageError($"\"{given}\" is not empty.");

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["dir"] = copied.Directory,
            [from.Kind] = from.Slug,
            ["next"] = "Ready to run with icicle run, serve, or desktop.",
        };
        await io.Stdout.WriteLineAsync(JsonUtil.ToCompactJson(payload)).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> DesktopCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var parsed = Launch.ParseDesktop(args);

        var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            MaxFrames = parsed.Window.MaxFrames,
            RecordPath = parsed.RecordPath,
            StopOnFailure = parsed.RecordPath is not null,
            UpscaleQuality = parsed.Window.UpscaleQuality,
            UpscaleSharpness = parsed.Window.UpscaleSharpness,
            Http = parsed.Http,
            OnListening = url => _ = WriteServingInfoAsync(io.Stderr, "Desktop inspection at", url),
            Host = new DesktopAppHostOptions
            {
                App = opts.Equip(parsed.App),
                FixedDt = parsed.Window.FixedDt,
                Upscaler = parsed.Window.Upscaler ?? "auto",
                Addon = opts.DesktopAddon,
                Window = new DesktopWindowOptions
                {
                    Title = parsed.Window.Title ?? "Icicle Desktop",
                    Width = parsed.Window.Width ?? 1280,
                    Height = parsed.Window.Height ?? 720,
                    Headless = parsed.Window.Headless,
                },
            },
        }, ct).ConfigureAwait(false);

        await io.Stdout.WriteLineAsync(JsonUtil.ToCompactJson(DesktopResultToJson(result))).ConfigureAwait(false);
        return result.Ok ? 0 : 1;
    }

    private static async Task<int> EditorCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var launch = await Launch.ParseEditorAsync(args, opts.ConfigDir, ct).ConfigureAwait(false);
        var runner = DefaultEditorCommandRunner.ForOptions(opts);
        return await runner.RunEditorAsync(launch, io, ct).ConfigureAwait(false);
    }

    private static async Task<int> EditorShotCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var launch = await Launch.ParseEditorShotAsync(args, opts.ConfigDir, ct).ConfigureAwait(false);
        var runner = DefaultEditorCommandRunner.ForOptions(opts);
        return await runner.RunEditorShotAsync(launch, io, ct).ConfigureAwait(false);
    }

    private static Task<int> ThemeCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct) =>
        ThemeCommand.RunAsync(args, io.Stdout, opts.ConfigDir, ct);

    private static Task<int> BenchCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct) =>
        Bench.BenchRunner.RunCommandAsync(args, io, opts, ct);

    private static long? ParseOptionalTimestamp(string? raw)
    {
        if (raw is null)
            return null;
        if (!ContentPack.TryParseBuildTimestamp(raw, out var ts))
            throw CliFlagParser.UsageError($"Invalid --timestamp \"{raw}\"; expected a positive 64-bit integer (Int64).");
        return ts;
    }

    internal static async Task WriteServingInfoAsync(TextWriter stderr, string message, string url)
    {
        var record = new JsonObject
        {
            ["level"] = "info",
            ["source"] = "cli",
            ["msg"] = $"{message} {url}",
            ["url"] = url,
        };
        await stderr.WriteLineAsync(JsonUtil.ToCompactJson(record)).ConfigureAwait(false);
        await stderr.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WaitForCancellationOrCloseAsync(Task closed, CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
        {
            await closed.ConfigureAwait(false);
            return;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(static s => ((TaskCompletionSource)s!).TrySetResult(), tcs);
        await Task.WhenAny(closed, tcs.Task).ConfigureAwait(false);
    }

    internal static JsonObject DesktopResultToJson(RunDesktopAppResult r)
    {
        var diag = r.UpscalerDiagnostic;
        var diagObj = new JsonObject
        {
            ["requested"] = diag.Requested,
            ["available"] = diag.Available,
            ["resolved"] = diag.Resolved?.ToWireName(),
            ["availableBackends"] = JsonUtil.StringArray(diag.AvailableBackends.Select(static k => k.ToWireName()).ToArray()),
        };
        if (diag.Reason is not null) diagObj["reason"] = diag.Reason;
        if (diag.LibraryName is not null) diagObj["libraryName"] = diag.LibraryName;
        if (diag.HardwareSummary is not null) diagObj["hardwareSummary"] = diag.HardwareSummary;

        var backends = new JsonArray();
        foreach (var b in r.Probe.Upscalers.Backends)
        {
            backends.Add((JsonNode?)new JsonObject
            {
                ["kind"] = b.Kind.ToWireName(),
                ["displayName"] = b.DisplayName,
                ["available"] = b.Available,
                ["hardwareMatch"] = b.HardwareMatch,
                ["libraryName"] = b.LibraryName,
                ["reason"] = b.Reason,
            });
        }

        var obj = new JsonObject
        {
            ["ok"] = r.Ok,
            ["host"] = r.Host,
            ["adapter"] = r.Adapter == GpuAdapterPreference.Hardware ? "hardware" : "software",
            ["frames"] = r.Frames,
            ["presentedFrames"] = r.PresentedFrames,
            ["mode"] = r.Mode,
            ["upscalerPreference"] = r.UpscalerPreference,
            ["upscalerDiagnostic"] = diagObj,
            ["probe"] = new JsonObject
            {
                ["vulkanAvailable"] = r.Probe.Vulkan.Available,
                ["platform"] = r.Probe.Upscalers.Platform,
                ["preferredNative"] = r.Probe.Upscalers.PreferredNative?.ToWireName(),
                ["backends"] = backends,
            },
        };
        if (r.Url is not null) obj["url"] = r.Url;
        return obj;
    }

    private static Task<int> McpCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct) =>
        McpCli.RunAsync(args, io.EffectiveStdin, io.Stdout, io.Stderr, opts.Equip, ct);
}
