using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;

namespace Icicle.Host.Native;

public sealed record ShotRequest(int Frame, string? Name = null, ImageTolerance? Tolerance = null);

public sealed record RunError(
    int Code,
    string Kind,
    string Message,
    string? Hint = null,
    string? Path = null,
    IReadOnlyList<string>? Candidates = null,
    JsonArray? Issues = null);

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
    /// <summary>The App to run.</summary>
    public required AppLaunchInputs Launch { get; init; }
    public int? Frames { get; init; }
    public double Dt { get; init; } = 1.0 / 60.0;
    public string? ScriptPath { get; init; }
    public RunScript? Script { get; init; }
    public IReadOnlyList<ShotRequest>? Shots { get; init; }
    public string OutDir { get; init; } = ".icicle/out";
    public string? GoldenDir { get; init; }
    public ImageTolerance? Tolerance { get; init; }
    public string? ExpectHash { get; init; }
    public int? HashEvery { get; init; }
    /// <inheritdoc cref="RunScriptOptions.DrawEvery"/>
    public int DrawEvery { get; init; } = 1;
    /// <summary>After every Step, how many to go back and to play again; null for none. The run ends with an error at the first that comes out different.</summary>
    public int? SyncTest { get; init; }
    public string? SavePath { get; init; }
    public bool ReadOnly { get; init; }
    public TextWriter? Log { get; init; }

    /// <summary>The place of this run in a game of several, null for a game of its own.</summary>
    internal PlayerTurns.Seat? Seat { get; init; }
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
    RunOptions? Inputs = null)
{
    /// <summary>How the recording of a published game came out, null when the script was none.</summary>
    public IReadOnlyList<string>? Notes { get; init; }

    /// <summary>What came of <see cref="RunOptions.SyncTest"/>, null without it.</summary>
    public SyncTestResult? SyncTest { get; init; }
}

/// <param name="Compared"><inheritdoc cref="Icicle.Core.SyncTest.Compared" path="/summary/node()"/></param>
/// <param name="Restarts"><inheritdoc cref="Icicle.Core.SyncTest.Restarts" path="/summary/node()"/></param>
/// <param name="DiffersAt"><inheritdoc cref="Icicle.Core.SyncTest.DiffersAt" path="/summary/node()"/></param>
/// <param name="Differences">What was different, first as it was the first time.</param>
public sealed record SyncTestResult(int Compared, int Restarts, int? DiffersAt, IReadOnlyList<WorldDifference> Differences);

/// <param name="Frame">The first frame at which the two are not the same; null when all of them are.</param>
/// <param name="Differences">What was different in the World then; null when it cannot be shown.</param>
/// <param name="Note">Why it cannot.</param>
public sealed record RunDivergence(int? Frame, IReadOnlyList<WorldDifference>? Differences, string? Note = null);

/// <summary>Deterministic headless App runner with script execution, golden image checks, the exit codes of <see cref="RunHeadlessAsync"/>, and run diffing.</summary>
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

    /// <summary>Maps an error kind to its process exit code: 4 GPU/environment, 2 bad input, 1 a check that failed, 130 interrupted, 3 runtime error.</summary>
    public static int ExitCodeOf(string kind) => kind switch
    {
        IcicleErrorCodes.Gpu => 4,
        IcicleErrorCodes.NotTheSame => 1,
        IcicleErrorCodes.Interrupted => 130,
        _ => InputErrorKinds.Contains(kind) ? 2 : 3,
    };

    public static JsonObject RunErrorToJson(RunError err)
    {
        ArgumentNullException.ThrowIfNull(err);
        var obj = new JsonObject
        {
            ["code"] = err.Code,
            ["kind"] = err.Kind,
            ["message"] = err.Message,
        };
        if (err.Hint is not null) obj["hint"] = err.Hint;
        if (err.Path is not null) obj["path"] = err.Path;
        if (err.Candidates is not null) obj["candidates"] = JsonUtil.StringArray(err.Candidates);
        if (err.Issues is not null) obj["issues"] = err.Issues.DeepClone();
        return obj;
    }

    /// <summary>Formats any exception into the standard CLI JSON error envelope and exit code.</summary>
    /// <param name="cancellationToken">What interrupts the command.</param>
    public static (int ExitCode, string Json) FormatCliError(Exception ex, CancellationToken cancellationToken = default)
    {
        var err = ToRunError(ex, cancellationToken);
        var exitCode = ExitCodeOf(err.Kind);
        var envelope = new JsonObject
        {
            ["ok"] = false,
            ["exitCode"] = exitCode,
            ["errors"] = new JsonArray((JsonNode?)RunErrorToJson(err)),
        };
        return (exitCode, $"{JsonUtil.ToCompactJson(envelope)}\n");
    }

    public static JsonObject RunResultToJson(RunResult r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var shotsArr = new JsonArray();
        foreach (var s in r.Shots)
        {
            var so = (JsonObject)s.RawResult.DeepClone();
            so["name"] = s.Name;
            so["path"] = s.Path;
            if (s.Golden is not null)
                so["golden"] = s.Golden.ToJson();
            shotsArr.Add((JsonNode?)so);
        }

        var expectsArr = new JsonArray();
        foreach (var e in r.Expects)
        {
            var eo = new JsonObject
            {
                ["index"] = e.Index,
                ["ok"] = e.Ok,
            };
            if (e.Diff is { Count: > 0 })
            {
                var diffArr = new JsonArray();
                foreach (var d in e.Diff)
                {
                    var dObj = new JsonObject
                    {
                        ["path"] = d.Path,
                        ["expected"] = d.Expected?.DeepClone(),
                    };
                    if (d.HasActual)
                        dObj["actual"] = d.Actual?.DeepClone();
                    diffArr.Add((JsonNode?)dObj);
                }
                eo["diff"] = diffArr;
            }
            expectsArr.Add((JsonNode?)eo);
        }

        var errorsArr = new JsonArray();
        foreach (var err in r.Errors)
            errorsArr.Add((JsonNode?)RunErrorToJson(err));

        var obj = new JsonObject
        {
            ["ok"] = r.Ok,
            ["exitCode"] = r.ExitCode,
            ["game"] = r.Game,
            ["seed"] = r.Seed,
            ["dt"] = r.Dt,
            ["frames"] = r.Frames,
            ["worldHash"] = r.WorldHash,
            ["uncovered"] = JsonUtil.StringArray(r.Uncovered),
            ["shots"] = shotsArr,
            ["expects"] = expectsArr,
            ["errors"] = errorsArr,
            ["logCounts"] = new JsonObject
            {
                ["debug"] = r.LogCounts.Debug,
                ["info"] = r.LogCounts.Info,
                ["warn"] = r.LogCounts.Warn,
                ["error"] = r.LogCounts.Error,
            },
            ["perf"] = r.Perf?.DeepClone(),
        };
        if (r.Executor is not null) obj["executor"] = r.Executor;
        if (r.Threads.HasValue) obj["threads"] = r.Threads.Value;
        if (r.Hashes is not null)
        {
            var hashArr = new JsonArray();
            foreach (var h in r.Hashes)
                hashArr.Add((JsonNode?)new JsonObject { ["frame"] = h.Frame, ["hash"] = h.Hash });
            obj["hashes"] = hashArr;
        }
        if (r.Notes is not null) obj["notes"] = JsonUtil.StringArray(r.Notes);
        if (r.SyncTest is { } sync)
        {
            obj["syncTest"] = new JsonObject { ["compared"] = sync.Compared, ["restarts"] = sync.Restarts };
            if (sync.DiffersAt is { } differs)
            {
                obj["syncTest"]!["differsAt"] = differs;
                obj["syncTest"]!["differences"] = new JsonArray([.. sync.Differences.Select(static difference => (JsonNode?)difference.ToJson())]);
            }
        }
        if (r.Inputs is not null)
            obj["inputs"] = RunInputsToJson(r.Inputs);
        return obj;
    }

    private static RunResult RunResultFromJson(JsonFields file, EnginePlugins? engine, Func<NativeHost, IHost>? wrapHost) =>
        new(
            Ok: file.Bool("ok"),
            ExitCode: file.Integer("exitCode"),
            Game: file.String("game"),
            Seed: SeedOf(file),
            Dt: file.Number("dt"),
            Frames: file.Integer("frames"),
            WorldHash: file.StringOrNull("worldHash"),
            Uncovered: [],
            Shots: [],
            Expects: [],
            Errors: [],
            LogCounts: new LogCounts(0, 0, 0, 0),
            Perf: file.Json("perf")?.DeepClone(),
            Executor: file.StringOrNull("executor"),
            Threads: file.IntegerOrNull("threads"),
            Hashes: file.ObjectsOrNull("hashes")?.Select(static h => new FrameHash(h.Integer("frame"), h.String("hash"))).ToArray(),
            Inputs: file.ObjectOrNull("inputs") is { } inputs ? RunInputsFromJson(inputs, engine, wrapHost) : null);

    private static uint SeedOf(JsonFields file) =>
        file.Long("seed") is >= 0 and <= uint.MaxValue and var seed ? (uint)seed : throw file.Invalid("seed", "must be an unsigned 32-bit integer");

    /// <summary>Loads two JSON Run Results written by <c>--hash-every</c> and compares them.</summary>
    public static async Task<RunDivergence> DiffRunFilesAsync(
        string pathA,
        string pathB,
        EnginePlugins? engine = null,
        Func<NativeHost, IHost>? wrapHost = null,
        CancellationToken cancellationToken = default)
    {
        var a = await ReadRunResultFileAsync(pathA, engine, wrapHost, cancellationToken).ConfigureAwait(false);
        var b = await ReadRunResultFileAsync(pathB, engine, wrapHost, cancellationToken).ConfigureAwait(false);
        return await DiffRunsAsync(a, b, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RunResult> ReadRunResultFileAsync(
        string path,
        EnginePlugins? engine,
        Func<NativeHost, IHost>? wrapHost,
        CancellationToken ct)
    {
        string text;
        try
        {
            text = await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot read the Run Result \"{path}\": {ex.Message}",
                innerException: ex);
        }

        JsonObject? parsed;
        try
        {
            parsed = JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception ex)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"The Run Result \"{path}\" is not valid JSON: {ex.Message}",
                innerException: ex);
        }

        if (parsed is null)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"The Run Result \"{path}\" must be a JSON object.");

        var fields = new JsonFields(parsed, error: (key, why) =>
            new IcicleError(IcicleErrorCodes.InvalidInput, $"The Run Result \"{path}\" is wrong: \"{key}\" {why}."));
        return RunResultFromJson(fields, engine, wrapHost);
    }

    private static JsonObject RunInputsToJson(RunOptions o)
    {
        var l = o.Launch;
        var obj = new JsonObject
        {
            ["mode"] = l.Mode == AppMode.Edit ? "edit" : "play",
            ["seed"] = l.Seed,
            ["dt"] = o.Dt,
            ["executor"] = OpenedLaunch.ExecutorModeOf(l) switch
            {
                ExecutorMode.Auto => "auto",
                ExecutorMode.Parallel => "parallel",
                _ => "single",
            },
            ["gpu"] = l.GpuAdapter == GpuAdapterPreference.Hardware ? "hardware" : "software",
        };
        if (l.GamePath is not null) obj["game"] = l.GamePath;
        if (l.ScenePath is not null) obj["scene"] = l.ScenePath;
        if (l.AssetsDir is not null) obj["assets"] = l.AssetsDir;
        if (l.Root is not null) obj["root"] = l.Root;
        if (o.ScriptPath is not null) obj["script"] = o.ScriptPath;
        if (o.Frames.HasValue) obj["frames"] = o.Frames.Value;
        if (l.Threads.HasValue) obj["workers"] = l.Threads.Value;
        if (l.Baked.HasValue) obj["baked"] = l.Baked.Value;
        if (o.ReadOnly) obj["readOnly"] = true;
        if (l.Without is { Count: > 0 }) obj["without"] = JsonUtil.StringArray(l.Without);
        if (l.Configure is { Count: > 0 })
        {
            var cfg = new JsonObject();
            foreach (var (k, v) in l.Configure)
                cfg[k] = v.DeepClone();
            obj["configure"] = cfg;
        }
        return obj;
    }

    private static RunOptions RunInputsFromJson(JsonFields inputs, EnginePlugins? engine, Func<NativeHost, IHost>? wrapHost) =>
        new()
        {
            Launch = new AppLaunchInputs
            {
                GamePath = inputs.StringOrNull("game"),
                ScenePath = inputs.StringOrNull("scene"),
                AssetsDir = inputs.StringOrNull("assets"),
                Root = inputs.StringOrNull("root"),
                Seed = SeedOf(inputs),
                Mode = NativeAppHost.ModeOf(inputs),
                Without = inputs.StringsOrNull("without"),
                Configure = inputs.ObjectOrNull("configure") is { } configs
                    ? configs.Names.ToDictionary(static id => id, id => (configs.Json(id) as JsonObject ?? throw configs.Invalid(id, "must be an object")).DeepClone().AsObject(), StringComparer.Ordinal)
                    : null,
                ExecutorMode = NativeAppHost.ExecutorOf(inputs),
                Threads = inputs.IntegerOrNull("workers"),
                Baked = inputs.BoolOrNull("baked"),
                GpuAdapter = inputs.String("gpu") switch
                {
                    "hardware" => GpuAdapterPreference.Hardware,
                    "software" => GpuAdapterPreference.Software,
                    _ => throw inputs.Invalid("gpu", "must be hardware or software"),
                },
                Engine = engine ?? EnginePlugins.None,
                WrapHost = wrapHost,
            },
            ScriptPath = inputs.StringOrNull("script"),
            Frames = inputs.IntegerOrNull("frames"),
            Dt = inputs.Number("dt"),
            ReadOnly = inputs.BoolOrNull("readOnly") ?? false,
        };

    public static RunError ToRunError(Exception ex, CancellationToken cancellationToken = default)
    {
        var err = ex switch
        {
            IcicleError ie => ie,
            OperationCanceledException when cancellationToken.IsCancellationRequested => new IcicleError(IcicleErrorCodes.Interrupted, "Interrupted before it was done."),
            SceneError se => new IcicleError(
                IcicleErrorCodes.InvalidScene,
                $"Invalid Scene: {se.Message}.",
                hint: se.Hint,
                path: se.Path,
                candidates: se.Candidates),
            AppBuildError abe => new IcicleError("icicle.build_failed", abe.Message, innerException: abe),
            GpuException ge => new IcicleError(IcicleErrorCodes.Gpu, ge.Message, innerException: ge),
            _ => new IcicleError("icicle.runtime_error", ex.Message, innerException: ex),
        };
        return new RunError(err.JsonRpcCode, err.Code, err.Message, err.Hint, err.Path, err.Candidates, err.Data?["issues"] as JsonArray);
    }

    /// <summary>A headless run from its options up to the first Step: the script read, what a recording has to say applied, the App started. Keeps how far it came when that fails.</summary>
    private sealed class OpenRun(RunOptions options) : IAsyncDisposable
    {
        private HeadlessApp? _started;
        private RecordingReplay? _replay;

        /// <summary>What is run. A recording has changed it once the run is open.</summary>
        public RunOptions Options { get; private set; } = options;

        /// <summary>The steps of the script, and one for each shot after them.</summary>
        public IReadOnlyList<RunScriptStep> Steps { get; private set; } = [];

        public App? App => _started?.App;
        public string? Root => _started?.Root;
        public ScriptRunner? Runner { get; private set; }

        /// <summary>How a recording of another build came out, null when there is none.</summary>
        public List<string>? Notes { get; private set; }

        public async Task<(App App, ScriptRunner Runner)> OpenAsync(CancellationToken cancellationToken)
        {
            var script = await LoadScriptAsync(Options, cancellationToken).ConfigureAwait(false);
            if (script.Recording is { } recording)
            {
                (Options, var otherBuild) = GameplayRecordingFile.Apply(Options, recording);
                if (otherBuild is not null)
                {
                    Notes = [otherBuild];
                    _replay = new(recording, Notes.Add);
                }
            }

            async Task StartAsync() => _started = await OpenedLaunch.StartAsync(Options.Launch, _replay?.Lend(), cancellationToken).ConfigureAwait(false);
            await (Options.Seat?.TakeAsync(StartAsync) ?? StartAsync()).ConfigureAwait(false);
            Steps = [.. script.Steps, .. ShotSteps()];
            var app = _started!.App;
            Runner = new ScriptRunner(app, script with { Steps = Steps }, new RunScriptOptions(Options.Dt, Options.ReadOnly, Options.DrawEvery, GoOn: _replay is not null)
            {
                Step = Options.Seat is { } seat ? step => seat.StepAsync(app, step) : null,
            });
            return (app, Runner);
        }

        /// <summary>Has the recording say how the run came out.</summary>
        /// <param name="thrown">What ended it, null when it ran to its end.</param>
        public void End(Exception? thrown)
        {
            _replay?.End(Runner is null ? 0 : Runner.Frame + (thrown is null ? 0 : 1), Runner?.Differs, thrown);
            if (Notes is not null && Runner?.LeftOut is { Count: > 0 } left)
                Notes.Add($"The recording does not say when {string.Join(", ", left)} came, so the game waited for it to the end.");
        }

        private IEnumerable<RunScriptStep> ShotSteps()
        {
            if (Options.Shots is not { Count: > 0 } shots) return [];
            // Shots are written through the Host Files under the launch Root.
            if (Root is not { } root)
            {
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    "--shot writes under the launch Root, and this launch has none.",
                    hint: "Run a Project or a Game module, or give the launch a Root.");
            }
            return shots.Select(shot =>
            {
                var name = string.IsNullOrEmpty(shot.Name) ? $"frame-{shot.Frame}" : shot.Name;
                var path = Path.IsPathRooted(Options.OutDir)
                    ? Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(Options.OutDir, $"{name}.png"))).Replace('\\', '/')
                    : $"{Options.OutDir.TrimEnd('/', '\\').Replace('\\', '/')}/{name}.png";
                return new RunScriptStep(shot.Frame, "render.screenshot", new JsonObject { ["name"] = name, ["path"] = path });
            });
        }

        public async ValueTask DisposeAsync()
        {
            async Task EndAsync()
            {
                if (_started is not null) await _started.DisposeAsync().ConfigureAwait(false);
            }
            await (Options.Seat?.LeaveAsync(EndAsync) ?? EndAsync()).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs the Game or Project headlessly without ever throwing, returning structured results and exit code
    /// <c>0</c> (ok), <c>1</c> (expect/golden failure), <c>2</c> (invalid input/script/scene), <c>3</c> (runtime error),
    /// <c>4</c> (GPU error), or <c>130</c> (interrupted).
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

        var run = new OpenRun(options);
        SyncTest? syncTest = null;
        IReadOnlyList<WorldDifference> differences = [];
        long logCursor = 0;
        WorldHashResult? endHash = null;
        JsonNode? perf = null;
        var played = false;
        Exception? thrown = null;

        void FlushLog()
        {
            if (run.App is not { } app) return;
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
                    if (options.Seat is { } seat) obj["player"] = seat.Player;
                    if (r.Data is not null) obj["data"] = r.Data.DeepClone();
                    options.Log.WriteLine(JsonUtil.ToCompactJson(obj));
                }
            }
        }

        void RecordHash(int frame)
        {
            if (options.HashEvery is int every and > 0 && frame % every == 0) hashes.Add(new FrameHash(frame, HashOf(run.App!)));
        }

        void PlayAgain()
        {
            if (syncTest is null) return;
            differences = syncTest.AfterStep() ?? [];
            if (syncTest.DiffersAt is not { } differs) return;
            var first = differences.Count > 0 ? differences[0] : null;
            throw new IcicleError(IcicleErrorCodes.NotTheSame,
                $"Step {differs} came out different when it was played again{(first is null ? "" : $": {first.Path} was {first.Before?.ToJsonString() ?? "not there"} and then {first.After?.ToJsonString() ?? "not there"}")}{(differences.Count > 1 ? $", and {differences.Count - 1} more" : "")}.",
                hint: "Something that writes this goes by what is not in the World, such as a field of a class: keep that in a Component or a Resource.");
        }

        try
        {
            if (options.ReadOnly && !string.IsNullOrEmpty(options.SavePath))
                throw new IcicleError(IcicleErrorCodes.Forbidden, "save is not allowed in readOnly mode.");

            var (app, runner) = await run.OpenAsync(cancellationToken).ConfigureAwait(false);
            options = run.Options;
            var shotReqs = options.Shots ?? [];
            var firstShotIndex = run.Steps.Count - shotReqs.Count;
            if (options.SyncTest is { } back) syncTest = new(app, back);

            var lastStep = run.Steps.Select(static s => s.Frame).DefaultIfEmpty(0).Max();
            var defaultFrames = run.Steps.Count > 0 ? lastStep : 1;
            var targetFrames = Math.Max(options.Frames ?? defaultFrames, lastStep);

            var report = await runner.RunToAsync(
                targetFrames,
                new ScriptRunnerHooks(
                    BeforeStep: f => { RecordHash(f); syncTest?.BeforeStep(); return ValueTask.CompletedTask; },
                    AfterStep: _ => { FlushLog(); PlayAgain(); return ValueTask.CompletedTask; }),
                cancellationToken).ConfigureAwait(false);

            played = true;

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
                var shotName = JsonSchemaValidator.TryGetString(resObj["name"], out var sn)
                    ? sn
                    : (shotReq.Name ?? $"frame-{shotReq.Frame}");
                var shotPath = JsonSchemaValidator.TryGetString(resObj["path"], out var sp)
                    ? sp
                    : $"{options.OutDir.TrimEnd('/', '\\')}/{shotName}.png";

                GoldenResult? golden = null;
                if (!string.IsNullOrEmpty(options.GoldenDir))
                {
                    var fullShot = Path.GetFullPath(shotPath, run.Root!);
                    var bytes = await File.ReadAllBytesAsync(fullShot, cancellationToken).ConfigureAwait(false);
                    var goldenFile = Path.Combine(options.GoldenDir, $"{shotName}.png");
                    golden = await GoldenCompare.ExpectGoldenAsync(
                        PngCodec.Decode(bytes, verifyCrc: true),
                        goldenFile,
                        shotReq.Tolerance ?? options.Tolerance,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                shots.Add(new ShotOutcome(shotName, shotPath, (JsonObject)resObj.DeepClone(), golden));
            }

            RecordHash(runner.Frame);
            endHash = WorldHasher.Compute(app.World);

            if (options.ExpectHash is not null)
            {
                var ok = string.Equals(endHash.Hash, options.ExpectHash, StringComparison.Ordinal);
                IReadOnlyList<ExpectDifference>? diff = ok
                    ? null
                    : [new ExpectDifference("hash", JsonValue.Create(options.ExpectHash), true, JsonValue.Create(endHash.Hash))];
                expects.Add(new ExpectResult(run.Steps.Count, ok, diff));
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
            errors.Add(ToRunError(ex, cancellationToken));
            if (!played) thrown = ex;
        }
        // One that was interrupted has not come out in any way.
        if (thrown is not OperationCanceledException || !cancellationToken.IsCancellationRequested) run.End(thrown);

        string? executorKind = null;
        int? threads = null;
        if (run.App is { } ended)
        {
            FlushLog();
            executorKind = ended.ExecutorKind;
            threads = ended.Threads;
            try
            {
                var client = new ProtocolClient(ended.Inspection.CreateHandler(new InspectionServeOptions(ReadOnly: true)));
                perf = await client.CallAsync("perf.read", null, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // perf.read unavailable or failed during cleanup.
            }
        }
        var seed = run.App?.Seed ?? options.Launch.Seed ?? 0;
        try
        {
            await run.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ToRunError(ex));
        }

        var failed = expects.Any(static x => !x.Ok) ||
            shots.Any(static s => s.Golden is not null && s.Golden.Status is not (GoldenStatus.Match or GoldenStatus.Updated));
        var exitCode = failed ? 1 : 0;
        foreach (var err in errors)
        {
            var code = ExitCodeOf(err.Kind);
            if (code > exitCode) exitCode = code;
        }

        var gameLabel = !string.IsNullOrEmpty(options.Launch.GamePath)
            ? options.Launch.GamePath
            : (options.Launch.GamePlugin?.Name ?? string.Empty);

        return new RunResult(
            Ok: exitCode == 0,
            ExitCode: exitCode,
            Game: gameLabel,
            Seed: seed,
            Dt: options.Dt,
            Frames: run.Runner?.Frame ?? 0,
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
            Inputs: options.HashEvery.HasValue ? NormalizeInputsForReplay(options with { Launch = options.Launch with { Seed = seed } }) : null)
        {
            Notes = run.Notes,
            SyncTest = syncTest is null ? null : new(syncTest.Compared, syncTest.Restarts, syncTest.DiffersAt, differences),
        };
    }

    /// <summary>
    /// Runs one game for several players, each in an App of its own, a Step each by turns. Gives the results in the order of
    /// <paramref name="players"/>, which differ in their scripts alone; all run as long as the longest.
    /// </summary>
    public static async Task<RunResult[]> RunTogetherAsync(IReadOnlyList<RunOptions> players, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(players);
        var scripts = await Task.WhenAll(players.Select(player => LoadScriptAsync(player, cancellationToken))).ConfigureAwait(false);
        if (Array.Exists(scripts, static script => script.Recording is not null))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "A recording holds what all players did.", hint: "Run it without --players.");
        var launch = players[0].Launch;
        var starts = launch.Engine.Together(new PlayTogether(players.Count, launch.Start ?? new StartData(launch.Seed ?? 0), InTurns: true));
        var frames = players.Select((player, i) => Math.Max(
            player.Frames ?? 0, scripts[i].Steps.Select(static step => step.Frame).Concat(player.Shots?.Select(static shot => shot.Frame) ?? []).DefaultIfEmpty(1).Max())).Max();
        var turns = new PlayerTurns(players.Count);
        return await Task.WhenAll(players.Select((player, i) => Task.Run(() => RunHeadlessAsync(player with
        {
            Launch = player.Launch with { Start = starts[i] },
            Script = scripts[i],
            Frames = frames,
            Shots = player.Shots?.Select(shot => shot with { Name = $"{shot.Name ?? $"frame-{shot.Frame}"}-player{i + 1}" }).ToArray(),
            Seat = turns.Of(i),
        }, cancellationToken), CancellationToken.None))).ConfigureAwait(false);
    }

    /// <summary>
    /// Compares two runs made with <see cref="RunOptions.HashEvery"/>. Where their hashes differ, or one ended before the other,
    /// plays both again side by side to find the first frame that differs and what is different in it.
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

        if (parted is null && matched < 0)
        {
            static string Has(string which, RunResult run, int hashes) =>
                $"the {which} has {(hashes > 0 ? "some" : "none")}{(run.Ok ? "" : " and failed")}";
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"The Run Results cannot be compared, for no frame has a hash in both: {Has("first", a, ha.Count)}, {Has("second", b, hb.Count)}.");
        }
        if (parted is null && a.Frames == b.Frames) return new RunDivergence(null, []);

        // Without a hash that differs, they can still have parted between the last one and the end of the shorter.
        var last = parted ?? Math.Min(a.Frames, b.Frames);
        await using var runA = new OpenRun(a.Inputs!);
        await using var runB = new OpenRun(b.Inputs!);
        var (appA, runnerA) = await runA.OpenAsync(cancellationToken).ConfigureAwait(false);
        var (appB, runnerB) = await runB.OpenAsync(cancellationToken).ConfigureAwait(false);
        for (var frame = runnerA.Frame; frame <= last; frame++)
        {
            await runnerA.RunToAsync(frame, cancellationToken: cancellationToken).ConfigureAwait(false);
            await runnerB.RunToAsync(frame, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (frame <= matched || string.Equals(HashOf(appA), HashOf(appB), StringComparison.Ordinal)) continue;
            var detailA = SceneCodec.GetWorldDetail(appA.World);
            var detailB = SceneCodec.GetWorldDetail(appB.World);
            return new RunDivergence(frame, SceneCodec.DiffWorlds(detailA, detailB));
        }

        if (parted is not null)
            return new RunDivergence(parted, null, "Played again, the two come out the same: the game or the engine has changed since one of the results was made, or does not compute the same each time.");
        static string Ended(RunResult run) => $"at frame {run.Frames}{(run.Ok ? "" : " and failed")}";
        return new RunDivergence(last + 1, null, $"The first run ended {Ended(a)}, the second {Ended(b)}.");
    }

    private static string HashOf(App app) => WorldHasher.Compute(app.World).Hash;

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
            Launch = o.Launch with
            {
                // A relative Scene resolves from the launch's Root or Game, both made absolute here.
                GamePath = o.Launch.GamePath is null ? null : Path.GetFullPath(o.Launch.GamePath),
                AssetsDir = o.Launch.AssetsDir is null ? null : Path.GetFullPath(o.Launch.AssetsDir),
                Root = o.Launch.Root is null ? null : Path.GetFullPath(o.Launch.Root),
            },
            ScriptPath = o.ScriptPath is null ? null : Path.GetFullPath(o.ScriptPath),
            Shots = null,
            GoldenDir = null,
            SavePath = null,
            Log = null,
            Seat = null,
        };

    private static async Task<RunScript> LoadScriptAsync(RunOptions options, CancellationToken ct)
    {
        if (options.Script is not null) return options.Script;
        if (string.IsNullOrEmpty(options.ScriptPath)) return EmptyScript;
        return await GameplayRecordingFile.ReadAsync(options.ScriptPath, ct).ConfigureAwait(false);
    }
}
