using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Icicle.Core;

public enum AppMode
{
    Play,
    Edit,
}

public enum ExecutorMode
{
    Auto,
    Single,
    Parallel,
}

public sealed record AppOptions(
    IReadOnlyList<PluginRef> Plugins,
    IHost? Host = null,
    ExecutorMode ExecutorMode = ExecutorMode.Auto,
    ExecutorFactory? ExecutorFactory = null,
    int? Workers = null,
    bool Profile = true,
    IReadOnlyList<string>? Without = null,
    IReadOnlyDictionary<string, JsonObject>? Configure = null,
    AmbiguityPolicy Ambiguity = AmbiguityPolicy.Warn,
    AppMode Mode = AppMode.Play,
    WorldOptions? WorldOptions = null);

public sealed record AssembledApp(
    PluginResolution Resolution,
    IRegistry Registry,
    IReadOnlyList<FrozenSchedule> Schedules,
    ScheduleReport ScheduleReport);

/// <summary>
/// Top-level engine instance owning the frozen Registry, Schedules, unmanaged World,
/// Executor, structured Log, ScreenMessages, and Step profiling history (last 300 Steps).
/// </summary>
public sealed class App : IAsyncDisposable
{
    private enum LifecycleState
    {
        Created,
        Starting,
        Started,
        Disposed,
    }

    private const int ProfileHistoryCapacity = 300;

    private static readonly PluginDefinition CoreAppPlugin = CreateCoreAppPlugin();

    private static PluginDefinition CreateCoreAppPlugin()
    {
        var items = new List<IRegistrable>();
        for (var i = 0; i < CoreSchedules.Main.Count; i++)
        {
            var id = CoreSchedules.Main[i];
            var isSim = id is CoreSchedules.Startup or CoreSchedules.FixedUpdate or CoreSchedules.Update;
            var prev = i > 0 ? CoreSchedules.Main[i - 1] : null;
            items.Add(new ScheduleDefinition(
                id,
                isSim ? EditPolicy.Skip : null,
                prev is null ? null : new Anchors(After: [prev])));
        }
        items.Add(CoreResources.Time);
        items.Add(CoreResources.Clock);
        items.Add(CoreResources.FixedTime);
        items.Add(CoreResources.Rng);
        items.Add(CoreResources.FramePacing);
        items.Add(CoreResources.StepNumber);
        items.Add(CoreResources.Assets);
        items.Add(CoreResources.RedrawRequest);
        items.Add(CoreResources.ScreenMessages);
        items.Add(LaunchPolicy.Resource);
        items.Add(CoreComponents.ChildOf);
        items.Add(CoreComponents.SceneId);
        items.Add(SceneComponents.SceneInstance);
        items.Add(SceneComponents.Generated);
        items.Add(SceneComponents.SceneOverrides);
        items.Add(SceneComponents.SpawnedScene);
        items.Add(CoreMessages.AssetEvent);
        items.Add(SceneComponents.SceneAssetKind);
        items.Add(GameCatalog.Kind);
        items.Add(TerrainField.Kind);
        items.Add(TileMap.Kind);
        items.Add(TileSet.Kind);
        items.Add(CodeAssetKinds.Script);
        items.Add(CodeAssetKinds.Shader);
        items.Add(AssetStore.ApplyLoadsSystem);
        items.Add(SceneCodec.SpawnSceneInstancesSystem);
        items.Add(CorePerfCounters.EntityCount);

        return new PluginDefinition(
            "icicle.app",
            defaults: new JsonObject
            {
                ["seed"] = 0,
                ["fixedStep"] = 1.0 / 60.0,
                ["maxFixedSteps"] = 4,
            },
            register: items);
    }

    private readonly IReadOnlyList<ResolvedPlugin> _plugins;
    private readonly IReadOnlyList<FrozenSchedule> _schedules;
    private readonly ScheduleReport _scheduleReport;
    private readonly RegistryReport _registryReport;
    private readonly IExecutor _executor;
    private readonly ScheduleRuns _runs;
    private readonly ScreenState _screen;
    private readonly StepNumber _stepNumber;
    private readonly bool _collectProfile;
    private readonly List<Action> _stepListeners = [];
    private readonly List<ResolvedPlugin> _started = [];
    private readonly PluginContext _pluginContext;

    private LifecycleState _state = LifecycleState.Created;
    private Task? _startingTask;
    private Task? _disposingTask;
    private bool _stepping;
    private readonly Lock _stepGate = new();
    private readonly Lock _callGate = new();
    private int _calls;
    private TaskCompletionSource? _callsEnded;
    private bool _ranStartup;
    private Dictionary<string, double> _scheduleMs = new(StringComparer.Ordinal);
    private Dictionary<string, double> _scheduleMsScratch = new(StringComparer.Ordinal);
    private Dictionary<string, double> _systemMs = new(StringComparer.Ordinal);
    private Dictionary<string, double> _systemMsScratch = new(StringComparer.Ordinal);
    private StepProfile _profile = StepProfile.Empty;

    private App(
        AppMode mode,
        IHost host,
        int threads,
        IReadOnlyList<ResolvedPlugin> plugins,
        IRegistry registry,
        World world,
        AssetStore assets,
        IReadOnlyList<FrozenSchedule> schedules,
        ScheduleReport scheduleReport,
        RegistryReport registryReport,
        IExecutor executor,
        ScheduleRuns runs,
        EngineLog log,
        ScreenState screen,
        StepNumber stepNumber,
        bool collectProfile,
        RingFeed<StepProfileEntry> profiles)
    {
        Mode = mode;
        Host = host;
        Threads = threads;
        Instance = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        Registry = registry;
        World = world;
        Assets = assets;
        Log = log;
        Profiles = profiles;
        _plugins = plugins;
        _schedules = schedules;
        _scheduleReport = scheduleReport;
        _registryReport = registryReport;
        _executor = executor;
        _runs = runs;
        _screen = screen;
        _stepNumber = stepNumber;
        world.InsertObjectResource(CoreResources.Clock, Clock);
        _collectProfile = collectProfile;
        _pluginContext = new PluginContext(registry, world, host, OnStep);
    }

    public GameClock Clock { get; } = new();
    public AppMode Mode { get; }
    public string Instance { get; }
    public IHost Host { get; }
    public int Threads { get; }
    public IRegistry Registry { get; }
    public World World { get; }
    public AssetStore Assets { get; }
    public Protocol.InspectionServer? Inspection { get; private set; }
    public EngineLog Log { get; }
    public uint Seed => ReadUInt(_plugins[0].Config, "seed", 0u);
    public string ExecutorKind => _executor.Kind;
    public StepProfile Profile => _profile;
    public RingFeed<StepProfileEntry> Profiles { get; }
    public bool Stepping => _stepping;
    public bool IsDisposed => _state == LifecycleState.Disposed;

    public IReadOnlyDictionary<string, double> ScheduleTimings => _scheduleMs;
    public IReadOnlyDictionary<string, double> SystemTimings => _systemMs;

    public RegistryReport GetRegistryReport() => _registryReport;
    public ScheduleReport GetScheduleReport() => _scheduleReport;

    /// <summary>Runs <paramref name="action"/> on the calling thread while no Step or Redraw of this App runs; throws once the App is disposed.</summary>
    public void BetweenSteps(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_stepGate)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            action();
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> like <see cref="BetweenSteps"/>, but returns false instead once disposal began.
    /// Throws on the thread running this App's Step or Redraw, which the re-entrant gate would otherwise let in mid-Step.
    /// </summary>
    internal bool TryBetweenSteps(Action action)
    {
        lock (_stepGate)
        {
            if (_stepping)
                throw new InvalidOperationException("This thread is running a Step or Redraw of the App; code that waits for a Step boundary cannot run inside one.");
            if (IsDisposed) return false;
            action();
            return true;
        }
    }

    /// <summary>Counts running Inspection call code, so <see cref="DisposeAsync"/> releases the World only after <see cref="EndCall"/>; false once disposal began.</summary>
    internal bool BeginCall()
    {
        lock (_callGate)
        {
            if (IsDisposed) return false;
            _calls++;
            return true;
        }
    }

    internal void EndCall()
    {
        TaskCompletionSource? ended;
        lock (_callGate)
        {
            if (--_calls != 0) return;
            ended = _callsEnded;
        }
        ended?.SetResult();
    }

    public void OnStep(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _stepListeners.Add(listener);
    }

    /// <summary>Resolves Plugins, executes two-phase Build and Finish, and freezes Registry and Schedules.</summary>
    public static AssembledApp Assemble(
        IReadOnlyList<PluginRef> plugins,
        IReadOnlyList<string>? without = null,
        IReadOnlyDictionary<string, JsonObject>? configure = null,
        AmbiguityPolicy ambiguity = AmbiguityPolicy.Warn)
    {
        var roots = new List<PluginRef>(plugins.Count + 1) { CoreAppPlugin };
        roots.AddRange(plugins);

        var resolution = PluginResolver.Resolve(roots, new PluginResolveOptions(without, configure));
        var regBuilder = new RegistryBuilder(resolution.Graph);
        var placements = new Dictionary<string, SystemPlacement>(StringComparer.Ordinal);
        var added = new Dictionary<IRegistryKind, List<object>>(ReferenceEqualityComparer.Instance);

        var builders = new PluginAppBuilder[resolution.Plugins.Count];
        for (var i = 0; i < resolution.Plugins.Count; i++)
        {
            builders[i] = new PluginAppBuilder(resolution.Plugins[i].Plugin.Name, regBuilder, placements, added);
        }

        // Pass 1: Build
        for (var i = 0; i < resolution.Plugins.Count; i++)
        {
            var rp = resolution.Plugins[i];
            rp.Plugin.Build(builders[i], rp.Config);
        }

        // Pass 2: Finish (plugins can observe entries added by all other plugins during Build)
        for (var i = 0; i < resolution.Plugins.Count; i++)
        {
            var rp = resolution.Plugins[i];
            rp.Plugin.Finish(builders[i], rp.Config);
        }

        var registry = regBuilder.Build();
        var built = ScheduleBuilder.Build(registry, placements, ambiguity);
        return new AssembledApp(resolution, registry, built.Schedules, built.Report);
    }

    public static App Create(AppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var host = options.Host ?? NoHost.Instance;
        var mode = options.Mode;
        var isEdit = mode == AppMode.Edit;
        var choice = options.ExecutorFactory is null ? ChooseExecutor(options.ExecutorMode, host) : null;

        if (options.Workers is { } asked && WorkerThreads.Refusal(asked) is { } why)
            throw new ArgumentOutOfRangeException(nameof(options), $"workers {why}.");
        var workers = options.Workers ?? Math.Clamp(host.CoreBudget - 2, 1, WorkerThreads.Max);

        var assembled = Assemble(options.Plugins, options.Without, options.Configure, options.Ambiguity);
        var world = new World(assembled.Registry, options.WorldOptions);
        try
        {
            var appCfg = assembled.Resolution.Plugins[0].Config;
            var seed = ReadUInt(appCfg, "seed", 0u);
            var fixedStep = ReadFloat(appCfg, "fixedStep", 1f / 60f);
            var maxFixedSteps = ReadUInt(appCfg, "maxFixedSteps", 4u);

            world.InsertResource(CoreResources.FixedTime, ("step", fixedStep), ("maxSteps", maxFixedSteps));
            Xoshiro256StarStar.SeedWorld(world, seed);
            var stepNumber = new StepNumber { Value = -1 };
            world.InsertObjectResource(CoreResources.StepNumber, stepNumber);

            uint ReadFrame() => world.GetResourceWords(CoreResources.Time)[2];
            var log = new EngineLog(ReadFrame);
            var assets = new AssetStore(
                assembled.Registry,
                host.Files,
                msg => log.Write(LogLevel.Warn, "icicle.asset", msg),
                () => world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request());
            world.InsertObjectResource(CoreResources.Assets, assets);

            App? created = null;
            var screen = new ScreenState(
                () => host.Now(),
                () => created is not null && AppDriver.GetPaused(created).HasValue,
                () =>
                {
                    if (created is null) return false;
                    var p = AppDriver.GetPaused(created);
                    return isEdit ? p.HasValue : p == true;
                },
                () =>
                {
                    if (created is { _stepping: false })
                        world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
                });
            world.InsertObjectResource<IScreenMessages>(CoreResources.ScreenMessages, screen);

            var collectProfile = options.Profile && host.Now().HasValue;
            var profiles = new RingFeed<StepProfileEntry>(ProfileHistoryCapacity);

            IExecutor? executor = null;
            var runs = new ScheduleRuns(
                world,
                assembled.Schedules,
                new ScheduleRunOptions(
                    EditMode: isEdit,
                    Log: log,
                    Screen: screen,
                    Now: () => host.Now(),
                    SystemMs: () => created!._systemMs,
                    ExecutorKind: () => executor?.Kind ?? "single"));

            var execCtx = new ExecutorContext(world, () => created?._profile ?? StepProfile.Empty, runs.Begin);
            var useParallel = choice?.Kind == "parallel";
            executor = options.ExecutorFactory is not null
                ? options.ExecutorFactory(execCtx)
                : useParallel
                    ? new ParallelExecutor(execCtx, runs, workers)
                    : new SingleThreadExecutor(execCtx);

            var finalChoice = choice is not null
                ? (useParallel ? choice with { Workers = workers } : choice)
                : new ExecutorChoice(executor.Kind, "The App options give it.");

            var registryReport = RegistryReport.Create(
                assembled.Registry,
                assembled.Resolution.Plugins,
                assembled.Resolution.Backends,
                finalChoice);

            var threads = useParallel ? workers : 1;
            world.InsertObjectResource(LaunchPolicy.Resource, new LaunchPolicy(
                EcsPreference: EcsSettings.PlatformFixed is null,
                Executor: executor.Kind,
                Workers: threads,
                Baked: assets.Sources.Count > 0 && assets.Sources.All(static s => s.IsBaked)));
            created = new App(
                mode, host, threads, assembled.Resolution.Plugins,
                assembled.Registry, world, assets, assembled.Schedules, assembled.ScheduleReport,
                registryReport, executor, runs, log, screen, stepNumber, collectProfile, profiles);
            if (assembled.Registry.GetEntries(Protocol.InspectionMethodDefinition.Kind)
                .Any(static e => string.Equals(e.Plugin, Protocol.InspectionPlugin.Name, StringComparison.Ordinal)))
            {
                created.Inspection = new Protocol.InspectionServer(created);
            }
            return created;
        }
        catch
        {
            world.Dispose();
            throw;
        }
    }

    private static ExecutorChoice ChooseExecutor(ExecutorMode mode, IHost host)
    {
        if (mode == ExecutorMode.Single)
            return new ExecutorChoice("single", "The App options ask for it.");

        string? hostProblem =
            !host.SharedMemory ? "The Host cannot share memory between threads." :
            !host.CanBlock ? "The App Thread cannot block to wait for worker threads." :
            !host.Threads ? "The Host cannot start worker threads." :
            null;

        if (hostProblem is not null)
        {
            if (mode == ExecutorMode.Parallel)
            {
                throw new AppBuildError([
                    new BuildIssue(
                        "executor/unsupported-host",
                        hostProblem,
                        null,
                        "parallel",
                        "executor",
                        [],
                        "Use the Single-Thread Executor on this Host."),
                ]);
            }
            return new ExecutorChoice("single", hostProblem);
        }

        return new ExecutorChoice("parallel", "The Host supports shared-memory threads and blocking waits.");
    }

    private static uint ReadUInt(JsonObject obj, string key, uint fallback)
    {
        if (obj[key] is not JsonValue v) return fallback;
        if (v.TryGetValue<uint>(out var u)) return u;
        if (v.TryGetValue<int>(out var i) && i >= 0) return (uint)i;
        if (v.TryGetValue<long>(out var l) && l >= 0) return (uint)l;
        if (v.TryGetValue<double>(out var d) && d >= 0) return (uint)d;
        return fallback;
    }

    private static float ReadFloat(JsonObject obj, string key, float fallback)
    {
        if (obj[key] is not JsonValue v) return fallback;
        if (v.TryGetValue<float>(out var f)) return f;
        if (v.TryGetValue<double>(out var d)) return (float)d;
        if (v.TryGetValue<int>(out var i)) return i;
        return fallback;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_state != LifecycleState.Created)
            throw new InvalidOperationException("The App has already been started.");
        _state = LifecycleState.Starting;
        _startingTask = StartCoreAsync(cancellationToken);
        try
        {
            await _startingTask.ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                Log.Write(LogLevel.Error, "icicle.app", $"App cleanup after startup failed: {cleanup.Message}");
            }
            throw;
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        void AssertStarting()
        {
            if (_state == LifecycleState.Disposed)
                throw new InvalidOperationException("The App was disposed during startup.");
            cancellationToken.ThrowIfCancellationRequested();
        }

        AssertStarting();
        await _executor.StartAsync(cancellationToken).ConfigureAwait(false);
        AssertStarting();
        await Assets.StartIdsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var rp in _plugins)
        {
            AssertStarting();
            await rp.Plugin.StartAsync(_pluginContext, rp.Config, cancellationToken).ConfigureAwait(false);
            _started.Add(rp);
        }
        AssertStarting();
        _state = LifecycleState.Started;
    }

    public void Step(double dt)
    {
        if (_stepping)
            throw new InvalidOperationException("A Step is already running; Systems cannot step their own App.");
        if (!double.IsFinite(dt) || dt < 0.0)
            throw new ArgumentOutOfRangeException(nameof(dt), dt, $"dt must be a finite number of seconds >= 0, not {dt}.");

        // Checked under the gate: DisposeAsync marks the App disposed under it, so no Step overlaps teardown.
        _stepGate.Enter();
        if (_state != LifecycleState.Started)
        {
            _stepGate.Exit();
            throw new InvalidOperationException($"The App cannot step: it is {_state}, not Started.");
        }
        _stepping = true;
        var isEdit = Mode == AppMode.Edit;
        var step = ++_stepNumber.Value;
        var timeWords = World.GetResourceWords(CoreResources.Time);
        var timeFrame = timeWords[2];
        var prevScheduleMs = _scheduleMs;
        var prevSystemMs = _systemMs;
        _scheduleMs = _scheduleMsScratch;
        _systemMs = _systemMsScratch;
        _scheduleMs.Clear();
        _systemMs.Clear();

        var spans = _collectProfile ? new List<StepProfileSpan>() : null;
        var schedProfiles = _collectProfile ? new List<ScheduleProfile>(_schedules.Count) : null;
        var stepStartMs = _collectProfile ? (Host.Now() ?? 0.0) : 0.0;
        StepProfileEntry? profileEntry = null;

        try
        {
            var sourceDelta = dt;
            if (!isEdit) dt = Clock.Advance(dt);
            var stopped = !isEdit && Clock.Stopped;
            _screen.Step(isEdit ? 0.0 : sourceDelta);
            if (!isEdit)
            {
                SetF32(timeWords, 0, (float)dt);
                SetF32(timeWords, 1, GetF32(timeWords, 1) + (float)dt);
            }

            foreach (var sched in _schedules)
            {
                var startMs = Host.Now();
                var recording = spans is not null ? new ScheduleRecording(spans, 0) : null;

                if (string.Equals(sched.Id, CoreSchedules.Startup, StringComparison.Ordinal))
                {
                    if (!_ranStartup) _runs.Run(_executor, sched.Id, recording);
                }
                else if (string.Equals(sched.Id, CoreSchedules.FixedUpdate, StringComparison.Ordinal))
                {
                    if (isEdit) continue;
                    var fixedWords = World.GetResourceWords(CoreResources.FixedTime);
                    var fixedStep = (double)GetF32(fixedWords, 0);
                    var maxSteps = fixedWords[2];
                    var input = Registry.GetEntry(ResourceDefinition.Kind, CoreResources.InputState.Id) is not null
                        ? World.GetObjectResource<InputStateStore>(CoreResources.InputState)
                        : null;
                    input?.QueueFixedChanges(!stopped && fixedStep > 0.0 && maxSteps > 0);
                    if (stopped) continue;
                    var acc = (double)GetF32(fixedWords, 1) + dt;
                    SetF32(timeWords, 0, (float)fixedStep);

                    for (uint n = 0; fixedStep > 0.0 && acc >= fixedStep - 1e-9; n++)
                    {
                        if (n == maxSteps)
                        {
                            acc %= fixedStep;
                            break;
                        }
                        acc = Math.Max(0.0, acc - fixedStep);
                        SetF32(fixedWords, 1, (float)acc);
                        if (recording is not null) recording.Iteration = (int)n;
                        input?.BeginFixedUpdate();
                        try { _runs.Run(_executor, sched.Id, recording); }
                        finally { input?.EndFixedUpdate(); }
                        // Refresh in case a system modified FixedTime.
                        fixedStep = GetF32(fixedWords, 0);
                        maxSteps = fixedWords[2];
                        acc = GetF32(fixedWords, 1);
                    }
                    SetF32(fixedWords, 1, (float)acc);
                    SetF32(timeWords, 0, (float)dt);
                }
                else if (!stopped || sched.Id is CoreSchedules.First or CoreSchedules.Extract or CoreSchedules.Render)
                {
                    _runs.Run(_executor, sched.Id, recording);
                }
                else if (sched.Id is CoreSchedules.PostUpdate or CoreSchedules.Last)
                {
                    // Keep derived transforms and presentation current without advancing simulation.
                    _runs.Run(_executor, sched.Id, recording, editOnly: true);
                }

                if (startMs.HasValue && Host.Now() is double endMs)
                {
                    var wallMs = Math.Max(0.0, endMs - startMs.Value);
                    _scheduleMs[sched.Id] = wallMs;
                    if (schedProfiles is not null && recording is not null)
                    {
                        schedProfiles.Add(new ScheduleProfile(
                            sched.Id,
                            wallMs,
                            recording.WorkMs,
                            wallMs > 0.0 ? recording.WorkMs / wallMs : 0.0,
                            recording.CriticalPathMs,
                            recording.CriticalPath));
                    }
                }
            }

            World.Messages.EndStep();
            _ranStartup = true;
            if (!isEdit) timeWords[2] = unchecked(timeWords[2] + 1u);

            if (spans is not null && schedProfiles is not null && Host.Now() is double doneMs)
            {
                _profile = new StepProfile(spans, schedProfiles);
                profileEntry = new StepProfileEntry(
                    step, timeFrame, stepStartMs, Math.Max(0.0, doneMs - stepStartMs), schedProfiles, spans);
            }
            _scheduleMsScratch = prevScheduleMs;
            _systemMsScratch = prevSystemMs;
        }
        catch
        {
            _scheduleMs = prevScheduleMs;
            _systemMs = prevSystemMs;
            throw;
        }
        finally
        {
            if (profileEntry is not null) Profiles.Push(profileEntry);
            else Profiles.PushGap();
            _stepping = false;
            _stepGate.Exit();
        }

        foreach (var listener in _stepListeners) listener();
    }

    public bool Redraw()
    {
        if (_stepping)
            throw new InvalidOperationException("A Step is already running; Systems cannot redraw their own App.");
        _stepGate.Enter();
        if (_state != LifecycleState.Started || !_ranStartup)
        {
            _stepGate.Exit();
            return false;
        }
        _stepping = true;
        var savedSystemMs = _systemMs;
        _systemMs = _systemMsScratch;
        _systemMs.Clear();
        try
        {
            foreach (var sched in _schedules)
            {
                if (!string.Equals(sched.Id, CoreSchedules.Startup, StringComparison.Ordinal) &&
                    !string.Equals(sched.Id, CoreSchedules.FixedUpdate, StringComparison.Ordinal))
                {
                    _runs.Run(_executor, sched.Id, recording: null, editOnly: true);
                }
            }
        }
        finally
        {
            _systemMs = savedSystemMs;
            _stepping = false;
            _stepGate.Exit();
        }

        foreach (var listener in _stepListeners) listener();
        return true;
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource disposed;
        // Waits for a running Step, Redraw or BetweenSteps action, whichever thread runs it. Only the first caller disposes.
        lock (_stepGate)
        {
            if (_disposingTask is not null) return new ValueTask(_disposingTask);
            _state = LifecycleState.Disposed;
            disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposingTask = disposed.Task;
        }
        // Inspection call code running at this point ends before anything is released.
        Task callsEnded;
        lock (_callGate)
        {
            callsEnded = _calls == 0
                ? Task.CompletedTask
                : (_callsEnded ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        DisposeCoreAsync(callsEnded).ContinueWith(
            static (done, state) => ((TaskCompletionSource)state!).SetFromTask(done),
            disposed,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return new ValueTask(disposed.Task);
    }

    private async Task DisposeCoreAsync(Task callsEnded)
    {
        await callsEnded.ConfigureAwait(false);
        if (_startingTask is not null)
        {
            try { await _startingTask.ConfigureAwait(false); }
            catch { /* startup errors are surfaced to StartAsync caller */ }
        }

        var errors = new List<Exception>();
        for (var i = _started.Count - 1; i >= 0; i--)
        {
            var rp = _started[i];
            try
            {
                await rp.Plugin.DisposeAsync(_pluginContext, rp.Config).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }
        _started.Clear();

        void SafeDispose(Action action)
        {
            try { action(); }
            catch (Exception ex) { errors.Add(ex); }
        }

        SafeDispose(_executor.Dispose);
        SafeDispose(Assets.Dispose);
        SafeDispose(_screen.Dispose);
        SafeDispose(World.Dispose);

        if (errors.Count == 1) ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors.Count > 1) throw new AggregateException("Multiple App cleanup steps failed.", errors);
    }

    private static float GetF32(Span<uint> words, int index) => BitConverter.UInt32BitsToSingle(words[index]);
    private static void SetF32(Span<uint> words, int index, float value) => words[index] = FieldSchema.FloatToCanonicalBits(value);

    private sealed class PluginAppBuilder(
        string plugin,
        RegistryBuilder registry,
        Dictionary<string, SystemPlacement> placements,
        Dictionary<IRegistryKind, List<object>> added) : IAppBuilder
    {
        public IAppBuilder Add<T>(RegistryKind<T> kind, T value) where T : class, IIdentified
        {
            registry.Add(plugin, kind, value);
            if (!added.TryGetValue(kind, out var list))
            {
                list = [];
                added[kind] = list;
            }
            list.Add(value);
            return this;
        }

        public IAppBuilder Replace<T>(RegistryKind<T> kind, string id, T value) where T : class, IIdentified
        {
            registry.Replace(plugin, kind, id, value);
            return this;
        }

        public IAppBuilder Disable<T>(RegistryKind<T> kind, string id) where T : class, IIdentified
        {
            registry.Disable(plugin, kind, id);
            return this;
        }

        public IAppBuilder Order<T>(RegistryKind<T> kind, string id, Anchors anchors) where T : class, IIdentified
        {
            registry.Order(plugin, kind, id, anchors);
            return this;
        }

        public IAppBuilder AddSystems(string scheduleId, IReadOnlyList<SystemDefinition> systems, SystemPlacementOptions? placement = null)
        {
            var sets = placement?.In is null ? Array.Empty<string>() : [.. placement.In];
            var anchors = (placement?.Before is not null || placement?.After is not null)
                ? new Anchors(placement.Before, placement.After)
                : null;
            foreach (var sys in systems)
            {
                Add(SystemDefinition.Kind, sys);
                placements.TryAdd(sys.Id, new SystemPlacement(scheduleId, sets));
                if (anchors is { HasAny: true }) registry.Order(plugin, SystemDefinition.Kind, sys.Id, anchors);
            }
            return this;
        }

        public IAppBuilder Register(params IRegistrable?[] items) => RegisterRange(items);

        public IAppBuilder RegisterRange(IEnumerable<IRegistrable?> items)
        {
            foreach (var item in items) item?.Apply(this);
            return this;
        }

        public IReadOnlyList<T> Added<T>(RegistryKind<T> kind) where T : class, IIdentified =>
            added.TryGetValue(kind, out var list) ? list.Cast<T>().ToArray() : [];
    }
}
