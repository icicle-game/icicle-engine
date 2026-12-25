using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;
using Icicle.IO;
using Icicle.Mcp;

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
    public IReadOnlyList<string>? TemplateRoots { get; init; }
    public string? ConfigDir { get; init; }
    public string? RepoRoot { get; init; }
    public string? NativeBuildDir { get; init; }
    public PublishProcessRunner? ProcessRunner { get; init; }
    public HttpClient? HttpClient { get; init; }
    public IDesktopNativeAddon? DesktopAddon { get; init; }
    public IGpu? Gpu { get; init; }
    /// <summary>Override default runtime engine plugins injected into <c>run</c>, <c>serve</c>, and <c>desktop</c>.</summary>
    public IReadOnlyList<PluginRef>? RuntimePlugins { get; init; }
    /// <summary>Override offline asset plugins injected into <c>bake</c>, <c>ids</c>, and <c>publish</c>.</summary>
    public IReadOnlyList<PluginRef>? OfflineAssetPlugins { get; init; }
    /// <summary>Optional override host wrapper; defaults to passing <see cref="NativeHost"/> directly.</summary>
    public Func<NativeHost, IHost>? WrapHost { get; init; }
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

            var runOpts = parsed.Options with
            {
                Launch = parsed.Options.Launch with
                {
                    ExtraPlugins = opts.RuntimePlugins ?? CliEnginePlugins.Default,
                    WrapHost = opts.WrapHost,
                    Gpu = opts.Gpu,
                },
                Log = logWriter ?? io.Stderr,
            };

            var result = await HeadlessRunner.RunHeadlessAsync(runOpts, ct).ConfigureAwait(false);
            var json = $"{JsonUtil.ToCompactJson(HeadlessRunner.RunResultToJson(result))}\n";
            if (parsed.ReportFile is not null)
            {
                await AtomicFile.WriteWholeAsync(
                    Path.GetFullPath(parsed.ReportFile),
                    Utf8NoBom.GetBytes(json),
                    ct).ConfigureAwait(false);
            }
            await io.Stdout.WriteAsync(json).ConfigureAwait(false);
            return result.ExitCode;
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
        HttpServing? httpServer = null;
        var launch = parsed.App with
        {
            ExtraPlugins = opts.RuntimePlugins ?? CliEnginePlugins.Default,
            WrapHost = opts.WrapHost,
            Gpu = opts.Gpu,
        };

        var appThread = new HeadlessAppThread();
        await using var appHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = launch,
            ReadOnly = parsed.ReadOnly,
            Paused = true,
            RequestFrame = appThread.RunFrame,
            OnAppsChanged = () => httpServer?.AppsChanged(),
        }, ct).ConfigureAwait(false);
        appThread.Start();

        try
        {
            if (parsed.Http is not null)
            {
                httpServer = await InspectionTransport.ServeHttpAsync(appHost, parsed.Http, appThread.Serve, ct).ConfigureAwait(false);
                try
                {
                    await WriteServingInfoAsync(io.Stderr, "Serving at", httpServer.Url).ConfigureAwait(false);
                    await WaitForCancellationOrCloseAsync(httpServer.Closed, ct).ConfigureAwait(false);
                }
                finally
                {
                    await httpServer.CloseAsync().ConfigureAwait(false);
                }
                return 0;
            }

            await InspectionTransport.ServeStdioLinesAsync(
                appHost,
                io.EffectiveStdin,
                io.Stdout,
                appThread.Serve,
                parsed.ReadOnly,
                ct).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            await appThread.StopAsync().ConfigureAwait(false);
        }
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
        var appFlags = Launch.ParseAppFlags(bag);
        var target = Launch.GameOf(bag.Positionals);
        var outFile = bag.GetString("out");

        LoadedGameRevision? loaded = null;
        try
        {
            var project = await GameLoader.OpenProjectAsync(target, baked: false, ct).ConfigureAwait(false);
            string codeRoot;
            string entryFull;
            string? hostRoot;
            if (project is not null)
            {
                var gameRel = await project.GetGamePathAsync().ConfigureAwait(false);
                codeRoot = Path.Combine(project.Root, project.Manifest.CodeDir);
                entryFull = Path.Combine(project.Root, gameRel);
                hostRoot = project.Root;
            }
            else
            {
                var full = Path.GetFullPath(target);
                if (!File.Exists(full))
                    throw CliFlagParser.UsageError($"Cannot load the Game \"{target}\": path does not exist.");
                codeRoot = full;
                entryFull = full;
                hostRoot = Path.GetDirectoryName(full);
            }

            loaded = GameLoader.LoadFromSource(codeRoot, entryFull);
            var plugins = new List<PluginRef>
            {
                InspectionPlugin.Instance,
                PluginRef.From(loaded.Plugin),
            };
            if (opts.RuntimePlugins is { Count: > 0 } extras)
                plugins.AddRange(extras);

            // Build the App without calling StartAsync so no plugin touches a GPU.
            await using var app = App.Create(new AppOptions(
                plugins,
                Host: new NativeHost(new NativeHostOptions { Root = hostRoot }),
                ExecutorMode: ExecutorMode.Single,
                Mode: appFlags.Mode ?? AppMode.Play,
                Without: appFlags.Without,
                Configure: appFlags.Configure));

            var handler = (app.Inspection ?? new InspectionServer(app)).CreateHandler(new InspectionServeOptions(ReadOnly: true));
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
        finally
        {
            loaded?.Unload();
        }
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
        var extraPlugins = opts.RuntimePlugins ?? CliEnginePlugins.Default;
        var wrapHost = opts.WrapHost;

        if (Directory.Exists(a) && Directory.Exists(b))
            return await DiffDirectoriesAsync(a, b, extraPlugins, wrapHost, io, ct).ConfigureAwait(false);

        var divergence = await HeadlessRunner.DiffRunFilesAsync(a, b, extraPlugins, wrapHost, ct).ConfigureAwait(false);
        var exitCode = divergence.Frame is null ? 0 : 1;
        var obj = new JsonObject
        {
            ["ok"] = exitCode == 0,
            ["exitCode"] = exitCode,
            ["frame"] = divergence.Frame,
            ["differences"] = WorldDifferencesToJson(divergence.Differences),
        };
        await io.Stdout.WriteLineAsync(JsonUtil.ToCompactJson(obj)).ConfigureAwait(false);
        return exitCode;
    }

    private static async Task<int> DiffDirectoriesAsync(
        string dirA,
        string dirB,
        IReadOnlyList<PluginRef> extraPlugins,
        Func<NativeHost, IHost>? wrapHost,
        CliIo io,
        CancellationToken ct)
    {
        var fullA = Path.GetFullPath(dirA);
        var fullB = Path.GetFullPath(dirB);
        var reportA = Path.Combine(fullA, "report.json");
        var reportB = Path.Combine(fullB, "report.json");

        int? partedFrame = null;
        IReadOnlyList<WorldDifference>? worldDiffs = [];
        if (File.Exists(reportA) && File.Exists(reportB))
        {
            var div = await HeadlessRunner.DiffRunFilesAsync(reportA, reportB, extraPlugins, wrapHost, ct).ConfigureAwait(false);
            partedFrame = div.Frame;
            worldDiffs = div.Differences;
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
            var cmp = GoldenCompare.CompareImages(NativePng.Decode(bytesB), NativePng.Decode(bytesA));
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

        var ok = partedFrame is null && !shotMismatch;
        var exitCode = ok ? 0 : 1;
        var obj = new JsonObject
        {
            ["ok"] = ok,
            ["exitCode"] = exitCode,
            ["frame"] = partedFrame,
            ["differences"] = WorldDifferencesToJson(worldDiffs),
            ["shots"] = shotDiffs,
        };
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
        var extraPlugins = opts.OfflineAssetPlugins ?? CliEnginePlugins.OfflineAssets;
        var result = await ProjectBaker.BakeAsync(dir, outDir, extraPlugins, cancellationToken: ct, buildTimestamp: buildTimestamp).ConfigureAwait(false);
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
            RepoRoot = opts.RepoRoot,
            NativeBuildDir = opts.NativeBuildDir,
            ExtraPlugins = opts.OfflineAssetPlugins ?? CliEnginePlugins.OfflineAssets,
            RunProcess = opts.ProcessRunner,
        }, ct).ConfigureAwait(false);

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
            ExtraPlugins = opts.OfflineAssetPlugins ?? CliEnginePlugins.OfflineAssets,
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

        var extraPlugins = opts.OfflineAssetPlugins ?? CliEnginePlugins.OfflineAssets;
        if (isList)
        {
            var items = await ProjectIds.ListAssetIdsAsync(dir, extraPlugins: extraPlugins, cancellationToken: ct).ConfigureAwait(false);
            foreach (var (id, path) in items)
                await io.Stdout.WriteLineAsync($"{id} {path}").ConfigureAwait(false);
            return 0;
        }

        if (isCheck)
        {
            var problems = await ProjectIds.CheckProjectIdsAsync(dir, extraPlugins: extraPlugins, cancellationToken: ct).ConfigureAwait(false);
            foreach (var p in problems)
                await io.Stderr.WriteLineAsync(p).ConfigureAwait(false);
            return problems.Count > 0 ? 1 : 0;
        }

        var assigned = await ProjectIds.AssignProjectIdsAsync(dir, fix: isFix, extraPlugins: extraPlugins, cancellationToken: ct).ConfigureAwait(false);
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

        var template = bag.GetString("template", "3d")!;
        var roots = opts.TemplateRoots ?? CliProjectSession.DefaultTemplateRoots(opts.RepoRoot);
        var available = CliProjectSession.StartTemplates(roots).Select(t => t.Slug).ToArray();
        var canonical = ProjectTemplateCopier.ResolveTemplateSlug(roots, template);

        CopyProjectTemplateResult copied = canonical is not null && available.Contains(canonical, StringComparer.Ordinal)
            ? await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, canonical, given, ct).ConfigureAwait(false)
            : CopyProjectTemplateResult.BadTemplate(available);

        if (!copied.IsOk)
        {
            if (copied.FailureReason == CopyProjectTemplateFailureReason.NotEmpty)
                throw CliFlagParser.UsageError($"\"{given}\" is not empty.");
            var near = RegistryRules.Closest(template, copied.Available);
            var choices = near.Count > 0 ? near : copied.Available;
            throw CliFlagParser.UsageError($"Unknown template \"{template}\"; use {CliFlagParser.OrList(choices)}.");
        }

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["dir"] = copied.Directory,
            ["template"] = canonical!,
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
        var launch = parsed.App with
        {
            ExtraPlugins = opts.RuntimePlugins ?? CliEnginePlugins.Default,
            WrapHost = opts.WrapHost,
            Gpu = opts.Gpu,
        };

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
                App = launch,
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

    internal static async Task WaitForCancellationOrCloseAsync(Task closed, CancellationToken ct)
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
        CliAppOptions _,
        CancellationToken ct) =>
        McpCli.RunAsync(args, io.EffectiveStdin, io.Stdout, io.Stderr, ct);
}
