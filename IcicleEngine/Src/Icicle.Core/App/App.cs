using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Icicle.Core;

public enum AppMode
{
    Play,
    Edit,
}

/// <summary>Whether the Systems of a game share several threads.</summary>
public enum ExecutorMode
{
    /// <summary>Several threads where the device can, one otherwise.</summary>
    Auto,
    /// <summary>Every System runs on one thread, one after the other.</summary>
    Single,
    /// <summary>Several threads; the game does not start where the device cannot.</summary>
    Parallel,
}

public sealed record AppOptions(
    IReadOnlyList<PluginRef> Plugins,
    IHost? Host = null,
    ExecutorMode ExecutorMode = ExecutorMode.Auto,
    int? Workers = null,
    bool Profile = true,
    IReadOnlyList<string>? Without = null,
    IReadOnlyDictionary<string, JsonObject>? Configure = null,
    AmbiguityPolicy Ambiguity = AmbiguityPolicy.Warn,
    AppMode Mode = AppMode.Play,
    WorldOptions? WorldOptions = null,
    bool EcsPreference = false,
    Func<string, IReadOnlyList<string>>? OffPluginsOf = null,
    Action<LogRecord>? Echo = null,
    StartData? Start = null);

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

    internal static readonly PluginDefinition CoreAppPlugin = CreateCoreAppPlugin();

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
        items.Add(CoreResources.StepSource);
        items.Add(StartData.Definition);
        items.Add(LocalPlayer.Definition);
        items.Add(CoreResources.StepNumber);
        items.Add(CoreResources.Assets);
        items.Add(CoreResources.RedrawRequest);
        items.Add(CoreResources.ScreenMessages);
        items.Add(ConsoleValues.Resource);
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
        items.Add(TileMap.Kind);
        items.Add(TileSet.Kind);
        items.Add(CodeAssetKinds.Script);
        items.Add(CodeAssetKinds.Shader);
        items.Add(AssetStore.ApplyLoadsSystem);
        items.Add(SceneCodec.SpawnSceneInstancesSystem);
        items.Add(CorePerfCounters.EntityCount);

        return new PluginDefinition(
            "icicle.app",
            icon: "game",
            config: Protocol.JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["seed"] = new() { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = uint.MaxValue, ["default"] = 0, ["description"] = "The same seed gives the same random numbers in every run." },
                ["fixedStep"] = new()
                {
                    ["type"] = "number", ["minimum"] = 0, ["maximum"] = float.MaxValue, ["default"] = 1.0 / 60.0, ["x-icicle"] = new JsonObject { ["unit"] = "s", ["decimals"] = 4 },
                    ["description"] = "The time between two runs of Fixed Update, whatever the frame rate. 0 turns Fixed Update off.",
                },
                ["maxFixedSteps"] = new()
                {
                    ["type"] = "integer", ["minimum"] = 0, ["maximum"] = uint.MaxValue, ["default"] = 4,
                    ["description"] = "How often Fixed Update runs in one frame at most. After a longer frame the Game skips time instead of catching up.",
                },
            }),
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
    private readonly List<Action<Exception>> _failureListeners = [];
    private readonly List<Action> _systemsRunListeners = [];
    private readonly List<ResolvedPlugin> _started = [];
    private readonly Dictionary<ResourceDefinition, uint[]> _startedWith = [];
    private readonly PluginContext _pluginContext;

    private LifecycleState _state = LifecycleState.Created;
    private Task? _startingTask;
    private Task? _disposingTask;
    private readonly WorldTurns _turns = new();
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
        _pluginContext = new PluginContext(this, registry, world, host, log, OnStep, OnSystemsRun, runs.WriterAt);
    }

    public GameClock Clock { get; } = new();
    public AppMode Mode { get; }
    public string Instance { get; }
    public IHost Host { get; }
    public int Threads { get; }
    public IRegistry Registry { get; }
    /// <summary>The World with every Entity and Resource of the game.</summary>
    public World World { get; }
    public AssetStore Assets { get; }

    /// <summary>The App's Inspection Protocol server, made for the first caller: an App nobody asks pays nothing for it. Throws without <see cref="Protocol.InspectionPlugin"/>.</summary>
    public Protocol.InspectionServer Inspection
    {
        get
        {
            if (Volatile.Read(ref _inspection) is { } made) return made;
            using var turn = _turns.Begin();
            return _inspection ??= new(this);
        }
    }

    private Protocol.InspectionServer? _inspection;
    public EngineLog Log { get; }
    public uint Seed => Start.Seed;
    internal StartData Start { get; private init; } = null!;
    public string ExecutorKind => _executor.Kind;
    public StepProfile Profile => _profile;
    public RingFeed<StepProfileEntry> Profiles { get; }

    /// <summary>What <see cref="AppDriver.Pause(App)"/> or its undoing last said while the App had no Driver.</summary>
    internal bool? PausedUndriven { get; set; }
    /// <summary>Whether it stands still until its first picture is whole. Nobody has paused it then, whatever its Driver says.</summary>
    internal bool AwaitsPicture { get; set; }
    public bool Stepping => _turns.SystemsRun;
    public bool IsDisposed => _turns.Closed;

    public IReadOnlyDictionary<string, double> ScheduleTimings => _scheduleMs;
    public IReadOnlyDictionary<string, double> SystemTimings => _systemMs;

    public RegistryReport GetRegistryReport() => _registryReport;
    public ScheduleReport GetScheduleReport() => _scheduleReport;

    /// <summary>Begins a turn on the World; see <see cref="WorldTurns"/>.</summary>
    internal WorldTurns.Turn BeginTurn() => _turns.Begin();

    /// <summary>
    /// An image of all that the next Step goes by, to go back to. What is equal in <paramref name="previous"/> is shared with it.
    /// </summary>
    public StepImage Capture(StepImage? previous = null) => Capture(previous, null, ofAll: false);

    /// <param name="spare">What to write into.</param>
    /// <param name="ofAll">Whether to leave out what only this machine has, such as the keys held.</param>
    internal StepImage Capture(StepImage? previous, WorldImage.Arrays? spare, bool ofAll)
    {
        using var turn = _turns.Begin();
        ObjectDisposedException.ThrowIf(!turn.Open, this);
        return new(World.Capture(previous?.World, spare), World.Messages.Capture(), _runs.Capture(),
            [.. World.ObjectResources.Where(resource => !(ofAll && resource.Definition.IsLocal)).Select(static resource => resource.Object).OfType<IGoesBack>().Distinct().Select(static resource => (resource, resource.Capture()))], _ranStartup);
    }

    /// <summary>Makes the App as it was at <paramref name="image"/>: the next Step is the one that followed then, with the same Entities.</summary>
    public void GoBack(StepImage image) => GoBack(image, soon: false);

    /// <param name="soon"><inheritdoc cref="World.GoBack" path="/param[@name='soon']"/></param>
    internal void GoBack(StepImage image, bool soon)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var turn = _turns.Begin();
        ObjectDisposedException.ThrowIf(!turn.Open, this);
        var objects = image.Objects;
        World.GoBack(image.World, soon);
        World.Messages.Put(image.Messages);
        _runs.Put(image.Systems);
        foreach (var (resource, was) in objects) resource.GoBack(was);
        _ranStartup = image.RanStartup;
        History?.Forget();
    }

    /// <summary>Runs <paramref name="action"/> on the calling thread as a turn on the World, which nothing else touches meanwhile; throws once the App is disposed.</summary>
    public void BetweenSteps(Action action) => ObjectDisposedException.ThrowIf(!TryBetweenSteps(action), this);

    /// <summary>Runs <paramref name="action"/> like <see cref="BetweenSteps"/>, but returns false instead once disposal began.</summary>
    internal bool TryBetweenSteps(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var turn = _turns.Begin();
        if (!turn.Open) return false;
        action();
        return true;
    }

    /// <summary>Runs <paramref name="listener"/> after each Step or Redraw, in its turn.</summary>
    public void OnStep(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _stepListeners.Add(listener);
    }

    /// <summary>
    /// Runs <paramref name="listener"/> when the Systems of a Step or Redraw have run, also when one of them failed, and before those of
    /// <see cref="OnStep"/>: to take off the World what was there for the picture alone.
    /// </summary>
    internal void OnSystemsRun(Action listener) => _systemsRunListeners.Add(listener);

    /// <summary>Runs <paramref name="listener"/> with what ended a Step before its end, in the turn of that Step. The World is as the failure left it.</summary>
    internal void OnStepFailed(Action<Exception> listener) => _failureListeners.Add(listener);

    /// <summary>The Steps kept to look at again, null for an App that keeps none.</summary>
    public StepHistory? History { get; private set; }

    /// <summary>Keeps the World after every Step from now on, as many Steps as go into <paramref name="limit"/> bytes. Only the Editor asks for it.</summary>
    public StepHistory KeepHistory(long limit = StepHistory.DefaultLimit)
    {
        if (Mode != AppMode.Play) throw new InvalidOperationException("Only an App in Play Mode has Steps to keep.");
        if (History is null)
        {
            History = new StepHistory(this, limit);
            if (World.FindObjectResource<DevConsole>(DevConsole.Resource) is { } console) console.Ran = line => History.Missed("console", line);
        }
        return History;
    }

    /// <summary>What draws sees all of the World as changed: other content took its place.</summary>
    internal void DrawAnew() => _runs.StartOver(CoreSchedules.Extract, CoreSchedules.Render);

    /// <summary>Resolves Plugins, executes two-phase Build and Finish, and freezes Registry and Schedules.</summary>
    public static AssembledApp Assemble(
        IReadOnlyList<PluginRef> plugins,
        IReadOnlyList<string>? without = null,
        IReadOnlyDictionary<string, JsonObject>? configure = null,
        AmbiguityPolicy ambiguity = AmbiguityPolicy.Warn,
        Func<string, IReadOnlyList<string>>? offPluginsOf = null)
    {
        var (resolution, builder, placements) = Collect(plugins, without, configure, offPluginsOf);
        var registry = builder.Build();
        var built = ScheduleBuilder.Build(registry, placements, ambiguity);
        return new AssembledApp(resolution, registry, built.Schedules, built.Report);
    }

    /// <summary>What <paramref name="plugins"/> add, before anyone checks that it makes a whole App.</summary>
    internal static (PluginResolution Resolution, RegistryBuilder Registry, Dictionary<string, SystemPlacement> Placements) Collect(
        IReadOnlyList<PluginRef> plugins,
        IReadOnlyList<string>? without = null,
        IReadOnlyDictionary<string, JsonObject>? configure = null,
        Func<string, IReadOnlyList<string>>? offPluginsOf = null)
    {
        var roots = new List<PluginRef>(plugins.Count + 1) { CoreAppPlugin };
        roots.AddRange(plugins);

        var resolution = PluginResolver.Resolve(roots, new PluginResolveOptions(without, configure, offPluginsOf));
        var regBuilder = new RegistryBuilder(resolution.Graph, offPluginsOf, without is { Count: > 0 }
            ? id => Collect(plugins).Registry.Added.FirstOrDefault(entry => entry.Id == id).Plugin
            : null);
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

        return (resolution, regBuilder, placements);
    }

    public static App Create(AppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var host = options.Host ?? NoHost.Instance;
        var mode = options.Mode;
        var isEdit = mode == AppMode.Edit;
        var choice = ChooseExecutor(options.ExecutorMode, host);

        if (options.Workers is { } asked && WorkerThreads.Refusal(asked) is { } why)
            throw new ArgumentOutOfRangeException(nameof(options), $"workers {why}.");
        var workers = options.Workers ?? Math.Clamp(host.CoreBudget - 2, 1, WorkerThreads.Max);

        var assembled = Assemble(options.Plugins, options.Without, options.Configure, options.Ambiguity, options.OffPluginsOf);
        var world = new World(assembled.Registry, options.WorldOptions);
        try
        {
            var config = new JsonFields(assembled.Resolution.Plugins[0].Config);
            var start = options.Start ?? new StartData((uint)config.Long("seed"));
            world.InsertObjectResource(StartData.Definition, start);
            world.InsertObjectResource(LocalPlayer.Definition, new LocalPlayer());

            world.InsertResource(CoreResources.FixedTime, ("step", config.Float("fixedStep")), ("maxSteps", (uint)config.Long("maxFixedSteps")));
            Xoshiro256StarStar.SeedWorld(world, start.Seed);
            var stepNumber = new StepNumber { Value = -1 };
            world.InsertObjectResource(CoreResources.StepNumber, stepNumber);

            uint ReadFrame() => world.GetResource(CoreResources.Time).Frame;
            var log = new EngineLog(ReadFrame, echo: options.Echo);
            var assets = new AssetStore(
                assembled.Registry,
                host.Files,
                msg => log.Write(LogLevel.Warn, "icicle.asset", msg),
                () => world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request(),
                host.AssignIds);
            world.InsertObjectResource(CoreResources.Assets, assets);

            App? created = null;
            // Real time passes only for a Driver; an App without one ages its messages by its Steps, also when it was paused.
            AppDriver? Driver() => created is null ? null : AppDriver.TryGet(created);
            var screen = new ScreenState(
                () => host.Now(),
                () => Driver() is not null,
                () => Driver() is { } driver && (isEdit || driver.Paused),
                () =>
                {
                    if (created is { Stepping: false })
                        world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
                });
            world.InsertObjectResource<ScreenState>(CoreResources.ScreenMessages, screen);

            world.InsertObjectResource(ConsoleValues.Resource, new ConsoleValues());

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
            var useParallel = choice.Kind == "parallel";
            executor = useParallel
                ? new ParallelExecutor(execCtx, runs, workers)
                : new SingleThreadExecutor(execCtx);

            var finalChoice = useParallel ? choice with { Workers = workers } : choice;

            var registryReport = RegistryReport.Create(
                assembled.Registry,
                assembled.Resolution.Plugins,
                assembled.Resolution.Backends,
                finalChoice);

            var threads = useParallel ? workers : 1;
            world.InsertObjectResource(LaunchPolicy.Resource, new LaunchPolicy(
                EcsPreference: options.EcsPreference,
                Executor: useParallel ? ExecutorMode.Parallel : ExecutorMode.Single,
                Workers: threads,
                Baked: assets.Sources.Count > 0 && assets.Sources.All(static s => s.IsBaked)));
            created = new App(
                mode, host, threads, assembled.Resolution.Plugins,
                assembled.Registry, world, assets, assembled.Schedules, assembled.ScheduleReport,
                registryReport, executor, runs, log, screen, stepNumber, collectProfile, profiles) { Start = start };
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
        if (Mode == AppMode.Edit)
        {
            foreach (var resource in WorldHasher.GetCoverage(Registry).Resources)
                if (!resource.IsObject) _startedWith[resource] = World.GetResourceWords(resource).ToArray();
        }
        _state = LifecycleState.Started;
    }

    /// <summary>
    /// Whether an Edit App still has <paramref name="resource"/> as it started with it. Then it comes from an option or from code
    /// and not from the author of the Scene.
    /// </summary>
    internal bool IsAsStarted(ResourceDefinition resource) =>
        _startedWith.TryGetValue(resource, out var words) && World.GetResourceWords(resource).SequenceEqual(words);

    /// <summary>Gives an Edit App the state Resources it started with.</summary>
    internal void RestoreResources()
    {
        foreach (var (resource, words) in _startedWith) World.InsertResource(resource, resource.Schema.ReadRecord(words, 0));
    }

    public void Step(double dt) => Step(new StepPlan(dt));

    internal void Step(StepPlan plan)
    {
        // One that is made again as a whole settles nothing and leaves nothing out.
        if (Retakes is { } retakes && plan.Take != Take.Whole) retakes.Step(plan);
        else Make(plan);
    }

    /// <inheritdoc cref="StepNumber.Plan"/>
    internal StepPlan Plan => _stepNumber.Plan;

    /// <inheritdoc cref="StepNumber.Elapsed"/>
    internal double? Elapsed { set => _stepNumber.Elapsed = value; }

    /// <summary>Has the App make Steps that it may go back over. To be asked for before the first Step.</summary>
    /// <inheritdoc cref="Retakes(App, ScheduleRuns, int)" path="/param"/>
    internal Retakes GoOver(int images) => Retakes = new(this, _runs, images);

    /// <summary>What has the App go back over its Steps, null for one that never does.</summary>
    internal Retakes? Retakes { get; private set; }

    /// <summary>Makes a Step without asking <see cref="Retakes"/> what is due before it. False when it was a guess that came to nothing.</summary>
    internal bool Make(StepPlan plan)
    {
        var (dt, draw) = plan;
        if (Stepping)
            throw new InvalidOperationException("A Step is already running; Systems cannot step their own App.");
        if (!double.IsFinite(dt) || dt < 0.0)
            throw new ArgumentOutOfRangeException(nameof(dt), dt, $"dt must be a finite number of seconds >= 0, not {dt}.");

        // Checked in the turn: DisposeAsync marks the App disposed in one, so no Step overlaps teardown.
        using var turn = _turns.Begin();
        if (_state != LifecycleState.Started)
            throw new InvalidOperationException($"The App cannot step: it is {_state}, not Started.");
        if (World.Shown is not null) History!.Show(null);
        _turns.SystemsRun = true;
        _stepNumber.Plan = plan;
        var retakes = Retakes;
        var isEdit = Mode == AppMode.Edit;
        var isAgain = plan.Take.HasFlag(Take.Again);
        // It has its number, and the time on the screen has passed.
        var isCounted = isAgain || plan.Take.HasFlag(Take.Whole);
        var step = isCounted ? _stepNumber.Value : ++_stepNumber.Value;
        var timeWords = World.GetResourceWords(CoreResources.Time);
        var timeFrame = TimeFrame.Read(timeWords, 0);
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
            if (!isCounted) _screen.Step(isEdit ? 0.0 : sourceDelta);
            if (!isEdit)
            {
                TimeDt.Write(timeWords, 0, (float)dt);
                TimeElapsed.Write(timeWords, 0, TimeElapsed.Read(timeWords, 0) + (float)dt);
            }

            foreach (var sched in _schedules)
            {
                if (retakes is { HasFailed: true })
                {
                    if (!isAgain) _runs.Miss(sched.Id);
                    continue;
                }
                if (sched.Id == CoreSchedules.Extract) retakes?.BeginPicture(dt);
                if (!draw && sched.Id == CoreSchedules.Render) continue;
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
                    var fixedStep = (double)FixedStep.Read(fixedWords, 0);
                    var maxSteps = FixedMaxSteps.Read(fixedWords, 0);
                    // The input that the player gives has been taken in.
                    var input = isAgain ? null : World.FindObjectResource<InputStateStore>(CoreResources.InputState);
                    input?.QueueFixedChanges(!stopped && fixedStep > 0.0 && maxSteps > 0);
                    if (stopped) continue;
                    var acc = FixedAccumulator.Read(fixedWords, 0) + dt;
                    TimeDt.Write(timeWords, 0, (float)fixedStep);

                    for (uint n = 0; fixedStep > 0.0 && acc >= fixedStep - 1e-9; n++)
                    {
                        if (n == maxSteps)
                        {
                            acc %= fixedStep;
                            break;
                        }
                        acc = Math.Max(0.0, acc - fixedStep);
                        FixedAccumulator.Write(fixedWords, 0, (float)acc);
                        if (recording is not null) recording.Iteration = (int)n;
                        input?.BeginFixedUpdate();
                        try { _runs.Run(_executor, sched.Id, recording); }
                        finally { input?.EndFixedUpdate(); }
                        // Refresh in case a system modified FixedTime.
                        fixedStep = FixedStep.Read(fixedWords, 0);
                        maxSteps = FixedMaxSteps.Read(fixedWords, 0);
                        acc = FixedAccumulator.Read(fixedWords, 0);
                    }
                    FixedAccumulator.Write(fixedWords, 0, (float)acc);
                    TimeDt.Write(timeWords, 0, (float)dt);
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
            if (!isEdit) TimeFrame.Write(timeWords, 0, unchecked(TimeFrame.Read(timeWords, 0) + 1u));

            if (spans is not null && schedProfiles is not null && Host.Now() is double doneMs)
            {
                _profile = new StepProfile(spans, schedProfiles);
                profileEntry = new StepProfileEntry(
                    step, timeFrame, stepStartMs, Math.Max(0.0, doneMs - stepStartMs), schedProfiles, spans);
            }
            _scheduleMsScratch = prevScheduleMs;
            _systemMsScratch = prevSystemMs;
        }
        catch (Exception failure)
        {
            _scheduleMs = prevScheduleMs;
            _systemMs = prevSystemMs;
            for (var i = 0; i < _failureListeners.Count; i++) _failureListeners[i](failure);
            throw;
        }
        finally
        {
            if (profileEntry is not null) Profiles.Push(profileEntry);
            else Profiles.PushGap();
            retakes?.EndPicture();
            _stepNumber.Plan = default;
            _turns.SystemsRun = false;
            for (var i = 0; i < _systemsRunListeners.Count; i++) _systemsRunListeners[i]();
        }

        if (retakes is { HasFailed: true }) return false;
        History?.Record();
        if (isAgain && !plan.Take.HasFlag(Take.Rest)) return true;
        if (isAgain) _runs.MissNone();
        for (var i = 0; i < _stepListeners.Count; i++) _stepListeners[i]();
        return true;
    }

    public bool Redraw() => Redraw(onlyDraws: false);

    /// <summary>Runs all of the <c>Extract</c> and <c>Render</c> Schedules without a Step, which leaves the World as it is.</summary>
    /// <param name="dt">The seconds since the last picture in which something may move.</param>
    internal void DrawAgain(double dt) => Redraw(onlyDraws: true, dt);

    private bool Redraw(bool onlyDraws, double dt = 0)
    {
        if (Stepping)
            throw new InvalidOperationException("A Step is already running; Systems cannot redraw their own App.");
        using var turn = _turns.Begin();
        if (_state != LifecycleState.Started || !_ranStartup) return false;
        _turns.SystemsRun = true;
        _stepNumber.IsRedraw = true;
        var savedSystemMs = _systemMs;
        _systemMs = _systemMsScratch;
        _systemMs.Clear();
        try
        {
            if (onlyDraws) Retakes?.BeginPicture(dt);
            // A past Step is as its own Systems left it: loads, streaming and previews wait for the present.
            var past = World.Shown is not null;
            foreach (var sched in _schedules)
            {
                if (past || onlyDraws
                    ? sched.Id is CoreSchedules.Extract or CoreSchedules.Render
                    : sched.Id is not (CoreSchedules.Startup or CoreSchedules.FixedUpdate))
                {
                    _runs.Run(_executor, sched.Id, recording: null, editOnly: !onlyDraws);
                }
            }
        }
        finally
        {
            if (onlyDraws) Retakes?.EndPicture();
            _stepNumber.IsRedraw = false;
            _systemMs = savedSystemMs;
            _turns.SystemsRun = false;
            for (var i = 0; i < _systemsRunListeners.Count; i++) _systemsRunListeners[i]();
        }

        for (var i = 0; i < _stepListeners.Count; i++) _stepListeners[i]();
        return true;
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource disposed;
        Task turnOver;
        // Waits for the running turn, whichever thread has it. Only the first caller disposes.
        using (_turns.Begin())
        {
            if (_disposingTask is not null) return new ValueTask(_disposingTask);
            _state = LifecycleState.Disposed;
            History?.StopContinuing();
            turnOver = _turns.Close();
            disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposingTask = disposed.Task;
        }
        DisposeCoreAsync(turnOver).ContinueWith(
            static (done, state) => ((TaskCompletionSource)state!).SetFromTask(done),
            disposed,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return new ValueTask(disposed.Task);
    }

    private async Task DisposeCoreAsync(Task turnOver)
    {
        // A handler or listener that disposes its own App ends before anything is released.
        await turnOver.ConfigureAwait(false);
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

    // Written field by field: SetResource would tell every Query that the World changed, at each Step.
    private static readonly ColumnField<float> TimeDt = CoreResources.Time.Schema.Column<float>("dt");
    private static readonly ColumnField<float> TimeElapsed = CoreResources.Time.Schema.Column<float>("elapsed");
    private static readonly ColumnField<uint> TimeFrame = CoreResources.Time.Schema.Column<uint>("frame");
    private static readonly ColumnField<float> FixedStep = CoreResources.FixedTime.Schema.Column<float>("step");
    private static readonly ColumnField<float> FixedAccumulator = CoreResources.FixedTime.Schema.Column<float>("accumulator");
    private static readonly ColumnField<uint> FixedMaxSteps = CoreResources.FixedTime.Schema.Column<uint>("maxSteps");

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
