using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.IO;

namespace Icicle.Host.Native;

public sealed record ShotRequest(int Frame, string? Name = null, ImageTolerance? Tolerance = null);

public sealed record RunError(
    int Code,
    string Kind,
    string Message,
    string? Hint = null,
    string? Path = null,
    IReadOnlyList<string>? Candidates = null);

public sealed record ShotOutcome(
    string Name,
    string Path,
    JsonObject RawResult,
    GoldenResult? Golden = null);

public sealed record ExpectResult(
    int Index,
    bool Ok,
    IReadOnlyList<ExpectDifference>? Diff = null);

public sealed record LogCounts(int Debug, int Info, int Warn, int Error);

public sealed record FrameHash(int Frame, string Hash);

public sealed record RunOptions
{
    public string? GamePath { get; init; }
    public IPlugin? GamePlugin { get; init; }
    public string? ScenePath { get; init; }
    public JsonObject? SceneDocument { get; init; }
    public string? AssetsDir { get; init; }
    public string? Root { get; init; }
    public IReadOnlyList<AssetMount>? Mounts { get; init; }
    public IReadOnlyList<PluginRef>? ExtraPlugins { get; init; }
    public int? Frames { get; init; }
    public double Dt { get; init; } = 1.0 / 60.0;
    public uint Seed { get; init; }
    public string? ScriptPath { get; init; }
    public RunScript? Script { get; init; }
    public IReadOnlyList<ShotRequest>? Shots { get; init; }
    public string OutDir { get; init; } = ".icicle/out";
    public string? GoldenDir { get; init; }
    public ImageTolerance? Tolerance { get; init; }
    public string? ExpectHash { get; init; }
    public int? HashEvery { get; init; }
    public string? SavePath { get; init; }
    public bool ReadOnly { get; init; }
    public ExecutorMode ExecutorMode { get; init; } = ExecutorMode.Single;
    public GpuAdapterPreference GpuAdapter { get; init; } = GpuAdapterPreference.Software;
    public IGpu? Gpu { get; init; }
    public TextWriter? Log { get; init; }
}

public sealed record RunResult(
    bool Ok,
    int ExitCode,
    string Game,
    uint Seed,
    double Dt,
    int Frames,
    string? WorldHash,
    IReadOnlyList<string> Uncovered,
    IReadOnlyList<ShotOutcome> Shots,
    IReadOnlyList<ExpectResult> Expects,
    IReadOnlyList<RunError> Errors,
    LogCounts LogCounts,
    JsonNode? Perf,
    string? Executor,
    int? Threads,
    IReadOnlyList<FrameHash>? Hashes = null,
    RunOptions? Inputs = null);

public sealed record RunDivergence(
    int? Frame,
    IReadOnlyList<WorldDifference>? Differences);

/// <summary>Deterministic headless App runner with script execution, golden image checks, exit codes 0..4, and run diffing.</summary>
public static class HeadlessRunner
{
    private static readonly HashSet<string> InputErrorKinds = new(StringComparer.Ordinal)
    {
        IcicleErrorCodes.InvalidInput,
        IcicleErrorCodes.InvalidScene,
        IcicleErrorCodes.InvalidScript,
        IcicleErrorCodes.MethodNotFound,
        IcicleErrorCodes.InvalidParams,
    };

    private static readonly RunScript EmptyScript = new(RunScript.CurrentFormat, []);

    /// <summary>Maps an error kind to its process exit code: 4 GPU/environment, 2 bad input, 3 runtime error.</summary>
    public static int ExitCodeOf(string kind) =>
        string.Equals(kind, IcicleErrorCodes.Gpu, StringComparison.Ordinal)
            ? 4
            : (InputErrorKinds.Contains(kind) ? 2 : 3);

    public static RunError ToRunError(Exception ex)
    {
        var err = ex switch
        {
            IcicleError ie => ie,
            SceneError se => new IcicleError(
                IcicleErrorCodes.InvalidScene,
                $"Invalid Scene: {se.Message}.",
                hint: se.Hint,
                path: se.Path,
                candidates: se.Candidates),
            AppBuildError abe => new IcicleError("icicle.build_failed", abe.Message),
            GpuException ge => new IcicleError(IcicleErrorCodes.Gpu, ge.Message, innerException: ge),
            _ => new IcicleError("icicle.runtime_error", ex.Message, innerException: ex),
        };
        return new RunError(err.JsonRpcCode, err.Code, err.Message, err.Hint, err.Path, err.Candidates);
    }

    /// <summary>
    /// Runs the Game or Project headlessly without ever throwing, returning structured results and exit code
    /// <c>0</c> (ok), <c>1</c> (expect/golden failure), <c>2</c> (invalid input/script/scene), <c>3</c> (runtime error),
    /// or <c>4</c> (GPU error).
    /// </summary>
    public static async Task<RunResult> RunHeadlessAsync(
        RunOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<RunError>();
        int debugCount = 0, infoCount = 0, warnCount = 0, errorCount = 0;
        var shots = new List<ShotOutcome>();
        var expects = new List<ExpectResult>();
        var hashes = new List<FrameHash>();

        App? app = null;
        LoadedGameRevision? loadedRev = null;
        ScriptRunner? runner = null;
        long logCursor = 0;
        WorldHashResult? endHash = null;
        JsonNode? perf = null;

        void FlushLog()
        {
            if (app is null) return;
            var batch = app.Log.Read(since: logCursor);
            logCursor = batch.Cursor;
            foreach (var r in batch.Records)
            {
                switch (r.Level)
                {
                    case LogLevel.Debug: debugCount++; break;
                    case LogLevel.Info: infoCount++; break;
                    case LogLevel.Warn: warnCount++; break;
                    case LogLevel.Error: errorCount++; break;
                }
                if (options.Log is not null)
                {
                    var obj = new JsonObject
                    {
                        ["frame"] = r.Frame,
                        ["level"] = r.Level.ToString().ToLowerInvariant(),
                        ["source"] = r.Source,
                        ["message"] = r.Message,
                    };
                    if (r.Data is not null) obj["data"] = r.Data.DeepClone();
                    options.Log.WriteLine(JsonUtil.ToCompactJson(obj));
                }
            }
        }

        void RecordHash(int frame)
        {
            if (app is not null && options.HashEvery is int every and > 0 && frame % every == 0)
            {
                hashes.Add(new FrameHash(frame, WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash));
            }
        }

        try
        {
            var script = await LoadScriptAsync(options, cancellationToken).ConfigureAwait(false);
            if (options.ReadOnly && !string.IsNullOrEmpty(options.SavePath))
                throw new IcicleError(IcicleErrorCodes.Forbidden, "save is not allowed in readOnly mode.");

            var started = await StartHeadlessAppAsync(options, cancellationToken).ConfigureAwait(false);
            app = started.App;
            loadedRev = started.Revision;
            var ioRoot = started.Root;

            var combinedSteps = new List<RunScriptStep>(script.Steps);
            var firstShotIndex = script.Steps.Count;
            var shotReqs = options.Shots ?? [];
            for (var i = 0; i < shotReqs.Count; i++)
            {
                var req = shotReqs[i];
                var name = string.IsNullOrEmpty(req.Name) ? $"frame-{req.Frame}" : req.Name;
                var relPath = $"{options.OutDir.TrimEnd('/', '\\').Replace('\\', '/')}/{name}.png";
                combinedSteps.Add(new RunScriptStep(
                    req.Frame,
                    "render.screenshot",
                    new JsonObject { ["name"] = name, ["path"] = relPath }));
            }

            var combined = new RunScript(script.Format, combinedSteps);
            runner = new ScriptRunner(app, combined, new RunScriptOptions(options.Dt, options.ReadOnly));

            var lastStep = combinedSteps.Count > 0 ? combinedSteps.Max(static s => s.Frame) : 0;
            var defaultFrames = combinedSteps.Count > 0 ? lastStep : 1;
            var targetFrames = Math.Max(options.Frames ?? defaultFrames, lastStep);

            var report = await runner.RunToAsync(
                targetFrames,
                new ScriptRunnerHooks(
                    BeforeStep: f => { RecordHash(f); return ValueTask.CompletedTask; },
                    AfterStep: _ => { FlushLog(); return ValueTask.CompletedTask; }),
                cancellationToken).ConfigureAwait(false);

            foreach (var step in report.Steps)
            {
                if (step.Error is not null)
                {
                    errors.Add(new RunError(
                        step.Error.Code,
                        step.Error.Kind,
                        step.Error.Message,
                        step.Error.Hint,
                        step.Error.Path,
                        step.Error.Candidates));
                }
                if (step.Expect is not null)
                    expects.Add(new ExpectResult(step.Index, step.Expect.Ok, step.Expect.Diff));

                var shotIdx = step.Index - firstShotIndex;
                if (shotIdx < 0 || shotIdx >= shotReqs.Count || step.Result is not JsonObject resObj)
                    continue;

                var shotReq = shotReqs[shotIdx];
                var shotName = JsonNodeRead.TryGetString(resObj["name"], out var sn)
                    ? sn
                    : (shotReq.Name ?? $"frame-{shotReq.Frame}");
                var shotPath = JsonNodeRead.TryGetString(resObj["path"], out var sp)
                    ? sp
                    : $"{options.OutDir.TrimEnd('/', '\\')}/{shotName}.png";

                GoldenResult? golden = null;
                if (!string.IsNullOrEmpty(options.GoldenDir))
                {
                    var fullShot = Path.GetFullPath(shotPath, ioRoot);
                    var bytes = await File.ReadAllBytesAsync(fullShot, cancellationToken).ConfigureAwait(false);
                    var goldenFile = Path.Combine(options.GoldenDir, $"{shotName}.png");
                    golden = await GoldenCompare.ExpectGoldenAsync(
                        NativePng.Decode(bytes),
                        goldenFile,
                        shotReq.Tolerance ?? options.Tolerance,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                shots.Add(new ShotOutcome(shotName, shotPath, (JsonObject)resObj.DeepClone(), golden));
            }

            RecordHash(runner.Frame);
            endHash = WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash);

            if (options.ExpectHash is not null)
            {
                var ok = string.Equals(endHash.Hash, options.ExpectHash, StringComparison.Ordinal);
                IReadOnlyList<ExpectDifference>? diff = ok
                    ? null
                    : [new ExpectDifference("hash", JsonValue.Create(options.ExpectHash), true, JsonValue.Create(endHash.Hash))];
                expects.Add(new ExpectResult(combinedSteps.Count, ok, diff));
            }

            if (!string.IsNullOrEmpty(options.SavePath))
            {
                var saved = SceneCodec.SaveScene(app.World);
                var toml = SceneCodec.SceneText(saved.Scene, app.Registry);
                await AtomicFile.WriteWholeAsync(options.SavePath, Encoding.UTF8.GetBytes(toml), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            errors.Add(ToRunError(ex));
        }

        string? executorKind = null;
        int? threads = null;
        if (app is not null)
        {
            FlushLog();
            executorKind = app.ExecutorKind;
            threads = app.Threads;
            try
            {
                var client = new ProtocolClient((app.Inspection ?? new InspectionServer(app)).CreateHandler(new InspectionServeOptions(ReadOnly: true)));
                perf = await client.CallAsync("perf.read", null, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // perf.read unavailable or failed during cleanup.
            }

            try
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(ToRunError(ex));
            }
        }
        loadedRev?.Unload();

        var failed = expects.Any(static x => !x.Ok) ||
            shots.Any(static s => s.Golden is not null && s.Golden.Status is not (GoldenStatus.Match or GoldenStatus.Updated));
        var exitCode = failed ? 1 : 0;
        foreach (var err in errors)
        {
            var code = ExitCodeOf(err.Kind);
            if (code > exitCode) exitCode = code;
        }

        var gameLabel = !string.IsNullOrEmpty(options.GamePath)
            ? options.GamePath
            : (options.GamePlugin?.Name ?? string.Empty);

        return new RunResult(
            Ok: exitCode == 0,
            ExitCode: exitCode,
            Game: gameLabel,
            Seed: options.Seed,
            Dt: options.Dt,
            Frames: runner?.Frame ?? 0,
            WorldHash: endHash?.Hash,
            Uncovered: endHash?.Uncovered ?? [],
            Shots: shots,
            Expects: expects,
            Errors: errors,
            LogCounts: new LogCounts(debugCount, infoCount, warnCount, errorCount),
            Perf: perf,
            Executor: executorKind,
            Threads: threads,
            Hashes: options.HashEvery.HasValue ? hashes : null,
            Inputs: options.HashEvery.HasValue ? NormalizeInputsForReplay(options) : null);
    }

    /// <summary>
    /// Compares two runs recorded with <see cref="RunOptions.HashEvery"/>, locates the first diverging frame,
    /// and replays both side by side to return structured <see cref="WorldDifference"/> entries.
    /// </summary>
    public static async Task<RunDivergence> DiffRunsAsync(
        RunResult a,
        RunResult b,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        var ha = BuildHashMap(a, "first");
        var hb = BuildHashMap(b, "second");

        var matched = -1;
        int? parted = null;
        foreach (var frame in ha.Keys.Where(hb.ContainsKey).OrderBy(static f => f))
        {
            if (!string.Equals(ha[frame], hb[frame], StringComparison.Ordinal))
            {
                parted = frame;
                break;
            }
            matched = frame;
        }

        if (!parted.HasValue)
            return new RunDivergence(null, []);

        var inputsA = a.Inputs!;
        var inputsB = b.Inputs!;
        (App App, LoadedGameRevision? Revision, string Root)? startedA = null;
        (App App, LoadedGameRevision? Revision, string Root)? startedB = null;
        try
        {
            startedA = await StartHeadlessAppAsync(inputsA, cancellationToken).ConfigureAwait(false);
            startedB = await StartHeadlessAppAsync(inputsB, cancellationToken).ConfigureAwait(false);
            var scriptA = await LoadScriptAsync(inputsA, cancellationToken).ConfigureAwait(false);
            var scriptB = await LoadScriptAsync(inputsB, cancellationToken).ConfigureAwait(false);
            var runnerA = new ScriptRunner(startedA.Value.App, scriptA, new RunScriptOptions(a.Dt));
            var runnerB = new ScriptRunner(startedB.Value.App, scriptB, new RunScriptOptions(b.Dt));

            var start = runnerA.Frame;
            for (var frame = start; frame <= parted.Value; frame++)
            {
                if (frame == start)
                {
                    await runnerA.RunToAsync(start, cancellationToken: cancellationToken).ConfigureAwait(false);
                    await runnerB.RunToAsync(start, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await runnerA.StepFrameAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    await runnerB.StepFrameAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                if (frame > matched)
                {
                    var appA = startedA.Value.App;
                    var appB = startedB.Value.App;
                    var hashA = WorldHasher.Compute(appA.World, appA.Assets.ResolveCanonicalForHash).Hash;
                    var hashB = WorldHasher.Compute(appB.World, appB.Assets.ResolveCanonicalForHash).Hash;
                    if (!string.Equals(hashA, hashB, StringComparison.Ordinal))
                    {
                        var detailA = SceneCodec.GetWorldDetail(appA.World, appA.Assets.ResolveCanonicalForHash);
                        var detailB = SceneCodec.GetWorldDetail(appB.World, appB.Assets.ResolveCanonicalForHash);
                        return new RunDivergence(frame, SceneCodec.DiffWorlds(detailA, detailB));
                    }
                }
            }

            return new RunDivergence(parted.Value, null);
        }
        finally
        {
            if (startedA.HasValue)
            {
                await startedA.Value.App.DisposeAsync().ConfigureAwait(false);
                startedA.Value.Revision?.Unload();
            }
            if (startedB.HasValue)
            {
                await startedB.Value.App.DisposeAsync().ConfigureAwait(false);
                startedB.Value.Revision?.Unload();
            }
        }
    }

    private static Dictionary<int, string> BuildHashMap(RunResult run, string which)
    {
        if (run.Hashes is null || run.Inputs is null)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"The {which} Run Result has no hashes; make it with --hash-every.");
        }
        var map = new Dictionary<int, string>(run.Hashes.Count + 1);
        foreach (var fh in run.Hashes) map[fh.Frame] = fh.Hash;
        if (run.WorldHash is not null) map[run.Frames] = run.WorldHash;
        return map;
    }

    private static RunOptions NormalizeInputsForReplay(RunOptions o) =>
        o with
        {
            GamePath = o.GamePath is null ? null : Path.GetFullPath(o.GamePath),
            ScenePath = o.ScenePath is null ? null : Path.GetFullPath(o.ScenePath),
            AssetsDir = o.AssetsDir is null ? null : Path.GetFullPath(o.AssetsDir),
            Root = o.Root is null ? null : Path.GetFullPath(o.Root),
            ScriptPath = o.ScriptPath is null ? null : Path.GetFullPath(o.ScriptPath),
            Shots = null,
            GoldenDir = null,
            SavePath = null,
            Log = null,
        };

    private static async Task<RunScript> LoadScriptAsync(RunOptions options, CancellationToken ct)
    {
        if (options.Script is not null) return options.Script;
        if (string.IsNullOrEmpty(options.ScriptPath)) return EmptyScript;
        string text;
        try
        {
            text = await File.ReadAllTextAsync(options.ScriptPath, Encoding.UTF8, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot read the Run Script \"{options.ScriptPath}\": {ex.Message}",
                innerException: ex);
        }
        return RunScriptCodec.Read(text);
    }

    private static async Task<(App App, LoadedGameRevision? Revision, string Root)> StartHeadlessAppAsync(
        RunOptions options,
        CancellationToken ct)
    {
        LoadedGameRevision? rev = null;
        App? app = null;
        try
        {
            IPlugin plugin;
            IReadOnlyList<AssetMount>? mounts = options.Mounts;
            var baked = false;
            var root = options.Root ?? Directory.GetCurrentDirectory();
            string? sceneFile = options.ScenePath is null ? null : Path.GetFullPath(options.ScenePath, root);

            if (!string.IsNullOrEmpty(options.GamePath))
            {
                var project = await GameLoader.OpenProjectAsync(options.GamePath, baked: options.AssetsDir is null, ct).ConfigureAwait(false);
                if (project is not null)
                {
                    root = options.Root ?? project.Root;
                    baked = project.Baked;
                    mounts ??= baked
                        ? AssetMounts.BakedMounts(project.Root, project.Manifest)
                        : AssetMounts.ProjectMounts(project.Root, project.Manifest, options.AssetsDir is null ? null : Path.GetFullPath(options.AssetsDir));
                    var startRel = options.ScenePath ?? await project.GetStartScenePathAsync().ConfigureAwait(false);
                    sceneFile = startRel is null ? null : GameLoader.SceneFileOf(project, startRel);

                    if (options.GamePlugin is not null)
                    {
                        plugin = options.GamePlugin;
                    }
                    else
                    {
                        var gameRel = await project.GetGamePathAsync().ConfigureAwait(false);
                        rev = GameLoader.LoadFromSource(
                            Path.Combine(project.Root, project.Manifest.CodeDir),
                            Path.Combine(project.Root, gameRel));
                        plugin = rev.Plugin;
                    }
                }
                else
                {
                    var fullFile = Path.GetFullPath(options.GamePath);
                    if (!File.Exists(fullFile))
                    {
                        throw new IcicleError(
                            IcicleErrorCodes.InvalidInput,
                            $"Cannot load the Game \"{options.GamePath}\": path does not exist.");
                    }
                    rev = GameLoader.LoadFromSource(fullFile, fullFile);
                    plugin = rev.Plugin;
                }
            }
            else if (options.GamePlugin is not null)
            {
                plugin = options.GamePlugin;
            }
            else
            {
                throw new IcicleError(IcicleErrorCodes.InvalidInput, "Name the Game plugin, source file, or Project directory to run.");
            }

            var sharedGpu = new Lazy<Func<Task<IGpuDevice>>>(() =>
                SharedGpuDevice.Create(options.Gpu ?? NativeGpuFactory.Create(options.GpuAdapter)));
            Func<Task<IGpuDevice>> gpuDevice = () => sharedGpu.Value();

            var host = new NativeHost(new NativeHostOptions
            {
                Name = "native",
                Root = root,
                GpuDevice = gpuDevice,
            });

            var plugins = new List<PluginRef>
            {
                InspectionPlugin.Instance,
                StoragePlugin.Instance,
            };
            if (mounts is { Count: > 0 })
                plugins.Add(baked ? BakedDirectoryPlugin.Create(mounts) : AssetDirectoryPlugin.Create(mounts));
            plugins.Add(PluginRef.From(plugin));
            if (options.ExtraPlugins is { Count: > 0 } extras)
                plugins.AddRange(extras);

            app = App.Create(new AppOptions(
                plugins,
                Host: host,
                ExecutorMode: options.ExecutorMode,
                Configure: new Dictionary<string, JsonObject>(StringComparer.Ordinal)
                {
                    ["icicle.app"] = new JsonObject { ["seed"] = options.Seed },
                }));
            await app.StartAsync(ct).ConfigureAwait(false);

            if (options.SceneDocument is not null)
            {
                SceneCodec.LoadScene(app.World, options.SceneDocument, SceneLoadMode.Replace);
            }
            else if (sceneFile is not null)
            {
                var raw = await ProjectManifestCodec.ReadSceneRawAsync(
                    options.ScenePath ?? sceneFile,
                    async () =>
                    {
                        try { return await File.ReadAllTextAsync(sceneFile, Encoding.UTF8, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                        {
                            throw new NotFoundError($"No scene \"{sceneFile}\".", ex);
                        }
                    }).ConfigureAwait(false);
                SceneCodec.LoadScene(app.World, raw, SceneLoadMode.Replace);
            }

            var startedApp = app;
            app = null;
            var startedRev = rev;
            rev = null;
            return (startedApp, startedRev, root);
        }
        finally
        {
            if (app is not null)
                await app.DisposeAsync().ConfigureAwait(false);
            rev?.Unload();
        }
    }
}
