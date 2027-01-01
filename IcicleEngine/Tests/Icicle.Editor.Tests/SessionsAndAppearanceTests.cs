using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Themes;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using Xunit;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class SessionsAndAppearanceTests
{
    private sealed class StubServices(ISelectionStore selection, AppCall? call = null) : IEditorServices
    {
        public List<EditorToast> Toasts { get; } = [];
        public List<string> Statuses { get; } = [];
        public Func<object, (bool, object?)>? OnQuickPick { get; set; }
        public bool PickFirstWhenUnhandled { get; set; }
        public Func<InputBoxSpec, string?>? OnInputBox { get; set; }

        public ISelectionStore Selection => selection;
        public string World => "default";
        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            call is not null ? call(method, parameters) : Task.FromResult<JsonNode?>(new JsonObject());
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec)
        {
            if (OnQuickPick is not null)
            {
                var (ok, val) = OnQuickPick(spec);
                if (ok) return Task.FromResult((true, (T?)val));
            }
            if (PickFirstWhenUnhandled && spec.Items.Count > 0)
                return Task.FromResult<(bool, T?)>((true, spec.Items[0].Value));
            return Task.FromResult((false, default(T)));
        }
        public Task<string?> InputBoxAsync(InputBoxSpec spec) =>
            Task.FromResult(OnInputBox?.Invoke(spec));
        public void Status(Func<MessageCatalog, string> receipt) => Statuses.Add(receipt(MessageCatalog.EnUs));
        public void Toast(EditorToast toast) => Toasts.Add(toast);
    }

    private sealed class StubRecoveryStore : IRecoveryStore
    {
        public string? Text { get; set; }
        public int WriteCount { get; private set; }
        public int RemoveCount { get; private set; }
        public Task<string?> ReadAsync() => Task.FromResult(Text);
        public Task WriteAsync(string text) { Text = text; WriteCount++; return Task.CompletedTask; }
        public Task RemoveAsync() { Text = null; RemoveCount++; return Task.CompletedTask; }
    }

    private sealed class MemoryPreferences : IUserPreferenceStore
    {
        public Dictionary<PreferenceFile, JsonObject> Files { get; } = [];
        public Dictionary<PreferenceFile, Exception> Unreadable { get; } = [];
        public List<UserThemeFile> Themes { get; } = [];
        public Dictionary<string, string> WrittenThemes { get; } = new(StringComparer.Ordinal);
        public List<string> DeletedThemes { get; } = [];

        public Task<JsonObject> ReadSettingsAsync(PreferenceFile file = PreferenceFile.Settings) =>
            Unreadable.TryGetValue(file, out var error)
                ? Task.FromException<JsonObject>(error)
                : Task.FromResult(Files.TryGetValue(file, out var doc) ? (JsonObject)doc.DeepClone() : new JsonObject());

        public Task<bool> WriteSettingAsync(string table, string key, JsonNode? value, PreferenceFile file = PreferenceFile.Settings)
        {
            if (!Files.TryGetValue(file, out var doc)) { doc = new JsonObject(); Files[file] = doc; }
            if (doc[table] is not JsonObject tbl) { tbl = new JsonObject(); doc[table] = tbl; }
            if (value is null) tbl.Remove(key);
            else tbl[key] = value.DeepClone();
            return Task.FromResult(true);
        }

        public Task WriteSettingsAsync(JsonObject doc, PreferenceFile file)
        {
            Files[file] = (JsonObject)doc.DeepClone();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<UserThemeFile>> ListThemesAsync() =>
            Task.FromResult<IReadOnlyList<UserThemeFile>>(Themes.ToArray());

        public Task<string> WriteThemeAsync(string id, string text)
        {
            WrittenThemes[id] = text;
            var path = $"/config/themes/{id}.toml";
            Themes.RemoveAll(t => t.Id == id);
            Themes.Add(new UserThemeFile(id, path, text));
            return Task.FromResult(path);
        }

        public Task DeleteThemeAsync(string id)
        {
            DeletedThemes.Add(id);
            Themes.RemoveAll(t => t.Id == id);
            return Task.CompletedTask;
        }
    }

    private sealed class StubProjectSession : IProjectSession
    {
        public IReadOnlyList<OfferedProject> Offered { get; init; } = [new("3d", IconName.Mesh), new("2d", IconName.Sprite), new("crowd", IconName.Avatar, IsExample: true)];
        public string Home => "/home/dev";
        public bool SupportsPublish { get; set; } = true;
        public bool SupportsPatch { get; set; } = true;
        public bool SupportsRevealPath { get; set; } = true;
        public HashSet<string> ValidProjects { get; } = ["/home/dev/alpha", "/home/dev/beta"];
        public HashSet<string> ExistingFolders { get; } = [];
        public List<PublishProjectRequest> Published { get; } = [];
        public List<PatchProjectRequest> Patched { get; } = [];
        public List<string> Revealed { get; } = [];
        public int CloseCount { get; private set; }

        /// <summary>The error of a Project that opens only with this Plugin turned on.</summary>
        public Dictionary<string, Exception> Without { get; } = [];
        public List<string[]> TurnedOn { get; } = [];

        public Task<OpenedProject> OpenAsync(string dir, IReadOnlyList<string>? turnOn = null)
        {
            TurnedOn.Add([.. turnOn ?? []]);
            if (!ValidProjects.Contains(dir))
                return Task.FromException<OpenedProject>(new IcicleError(IcicleErrorCodes.InvalidInput, $"Not a project: {dir}", hint: ProjectManifestCodec.NoProjectManifestHint));
            return Without.FirstOrDefault(missing => turnOn?.Contains(missing.Key) != true) is { Value: { } error }
                ? Task.FromException<OpenedProject>(error)
                : Task.FromResult(new OpenedProject(dir));
        }

        public OfferedProject? CreatedFrom { get; private set; }

        public Task<string?> CreateAsync(NewProject project)
        {
            CreatedFrom = project.From;
            var path = $"{project.Location}/{project.Name}";
            if (ExistingFolders.Contains(path)) return Task.FromResult<string?>(null);
            ValidProjects.Add(path);
            ExistingFolders.Add(path);
            return Task.FromResult<string?>(path);
        }

        public Task CloseAsync() { CloseCount++; return Task.CompletedTask; }

        public Task<IReadOnlyList<bool>> ExistsAsync(IReadOnlyList<string> paths) =>
            Task.FromResult<IReadOnlyList<bool>>(paths.Select(p => ValidProjects.Contains(p)).ToArray());

        public Task<BrowseResult> BrowseAsync(string dir) =>
            Task.FromResult(new BrowseResult(dir == "/" ? null : "/home", ["/home/dev/alpha"]));

        /// <summary>What a publish waits for before it ends.</summary>
        public Task Publishing { get; set; } = Task.CompletedTask;
        public IProgress<PublishProgress>? Progress { get; private set; }

        public async Task<PublishProjectResult> PublishAsync(PublishProjectRequest request, IProgress<PublishProgress>? progress = null)
        {
            Published.Add(request);
            Progress = progress;
            await Publishing;
            return new PublishProjectResult(request.Target, request.OutDir!, $"{request.OutDir}/game", 7, BuildTimestamp: request.BuildTimestamp);
        }

        public Task<PatchProjectResult> PatchAsync(PatchProjectRequest request)
        {
            Patched.Add(request);
            var ts = request.BuildTimestamp ?? 9001L;
            var packPath = request.OutPath!.EndsWith(".icpak", StringComparison.OrdinalIgnoreCase)
                ? request.OutPath
                : $"{request.OutPath}/patch-{ts}.icpak";
            return Task.FromResult(new PatchProjectResult(ts, packPath, null, 1, 2, request.DeleteEntries?.Count ?? 0, request.IncludeAssemblies?.Count ?? 0, 3));
        }

        public Task RevealPathAsync(string path) { Revealed.Add(path); return Task.CompletedTask; }
    }

    private sealed class StubProjectsHost(IProjectSession session, IUserPreferenceStore? prefs) : IProjectsHost
    {
        public string? CurrentPath { get; set; }
        public int RebuildCount { get; private set; }
        public List<string> RanCommands { get; } = [];
        public IProjectSession Session => session;
        public IUserPreferenceStore? Preferences => prefs;
        public string? Current() => CurrentPath;
        public async Task MoveToAsync(Func<Task<OpenedProject?>> swap)
        {
            var opened = await swap();
            CurrentPath = opened?.Path;
        }
        public Task<bool> GoOnAsync(CommandContext ctx) => Task.FromResult(true);
        public string? Keys(string commandId) => commandId == "project.open" ? "Ctrl+O" : null;
        public JsonObject? LastArgs { get; private set; }
        public void Run(string commandId, JsonObject? args = null)
        {
            RanCommands.Add(commandId);
            LastArgs = args;
        }
        public void Rebuild() => RebuildCount++;
        public List<EditorToast> Toasts { get; } = [];
        public void Toast(EditorToast toast) => Toasts.Add(toast);
        public List<string> Dismissed { get; } = [];
        public void Dismiss(string key) => Dismissed.Add(key);
        public Func<DateTimeOffset>? Clock => () => new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    }

    private static PlaySession Play(CorePanelTestHarness.RecordingRpc rpc, Action<EditorToast>? toast = null, Action? changed = null)
    {
        AppSession App(string id) => new(new AppSessionOptions(id, rpc.Connect, new SelectionModel(), static () => 0.0));
        return new PlaySession(new PlaySessionOptions(
            Main: App("main"),
            Game: App(PlaySession.PlayApp),
            Others: [App("play2"), App("play3"), App("play4")],
            Save: static (_, _, _, _) => Task.FromResult(true),
            Changed: changed ?? (static () => { }),
            Leaving: static () => Task.CompletedTask,
            Toast: toast));
    }

    private static EditorCommandRegistry Register(PlaySession play)
    {
        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var registry = new EditorCommandRegistry(() => new StubServices(selection), () => undo);
        play.Register(registry);
        return registry;
    }

    private static BuildContext MakeBuildContext()
    {
        var tokens = DesignTokens.Resolve(UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!, Density.Default);
        return new BuildContext(tokens, MessageCatalog.EnUs, id => new UiTooltip(id));
    }

    [Fact]
    public async Task PlayStartsPausesStepsResumesAndStops()
    {
        await using var rig = new RealAppRig();
        await rig.StartAsync();
        var (main, game) = (rig.Main, rig.Game);
        var saved = new List<(string Table, string Key, JsonNode? Value)>();
        var told = new List<string>();
        var play = new PlaySession(new PlaySessionOptions(
            Main: main,
            Game: game,
            Others: [],
            Save: (t, k, v, _) => { saved.Add((t, k, v)); return Task.FromResult(true); },
            Changed: () => { },
            Leaving: () => Task.CompletedTask));
        play.OnEntered(() => told.Add($"entered:{play.Shown.Id}:{play.AppOf("#7").Id}:{play.AppOf("hero").Id}"));
        play.OnLeft(() => told.Add($"left:{play.Shown.Id}:{play.AppOf("#7").Id}"));
        play.Register(rig.Registry);
        Task ClockAsync(Func<bool> met) => rig.UntilAsync(() =>
        {
            rig.Run(() => play.Frame(rig.Now));
            return met();
        });

        Assert.Equal((PlayState.Stopped, PlayState.Stopped), (play.State, play.ShownState));
        Assert.False((await rig.TryAsync("play.pause")).Ok);

        play.Configure(new JsonObject { ["play"] = new JsonObject { ["focusGameView"] = false } });
        Assert.False(play.FocusGameView);
        await rig.RunAsync("play.toggle-focus-game-view", new JsonObject { ["enabled"] = true });
        Assert.True(play.FocusGameView);
        Assert.Single(saved);

        // Start: the Editor shows the Play App, and numbered ids name its Entities, only from the next frame.
        await rig.RunAsync("play.toggle");
        Assert.Equal((PlayState.Running, PlayState.Stopped), (play.State, play.ShownState));
        Assert.Empty(told);
        Assert.Same(main, play.Shown);
        Assert.Same(main, play.AppOf("#7"));
        Assert.Single(rig.Sent("host.create_app"));

        await ClockAsync(() => play.Clock.Frame > 0);
        Assert.Equal(["entered:play:play:main"], told);
        Assert.True(play.Playing);
        Assert.Equal(PlayState.Running, play.ShownState);
        Assert.True(play.Clock.Time > 0.0);

        // The time of the Play App stands still while it is paused, but for the Step asked for.
        await rig.RunAsync("play.pause");
        Assert.Equal((PlayState.Paused, PlayState.Paused), (play.State, play.ShownState));
        var stood = rig.Now + 1000.0;
        await ClockAsync(() => rig.Now >= stood);
        var paused = play.Clock.Time;
        stood = rig.Now + 1000.0;
        await ClockAsync(() => rig.Now >= stood);
        Assert.Equal(paused, play.Clock.Time);
        await rig.RunAsync("play.step");
        await ClockAsync(() => play.Clock.Time > paused);
        await rig.RunAsync("play.pause");
        Assert.Equal(PlayState.Running, play.State);
        var stepped = play.Clock.Time + 0.1;
        await ClockAsync(() => play.Clock.Time > stepped);

        await rig.RunAsync("play.toggle");
        Assert.Equal((PlayState.Stopped, PlayState.Running), (play.State, play.ShownState));
        Assert.Single(rig.Sent("host.dispose_app"));

        // A stop and a start between two frames are both told, in order.
        await rig.RunAsync("play.toggle");
        Assert.Single(told);
        rig.Run(() => play.Frame(rig.Now));
        Assert.Equal(["entered:play:play:main", "left:main:main", "entered:play:play:main"], told);
        Assert.Same(game, play.Shown);
    }

    [Fact]
    public void PlayStartsAndStopsOnTheThreadThatDrainsTheTaskPumpEvenWhenRepliesArriveElsewhere()
    {
        var lost = false;
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) => Task.Run<JsonNode?>(() => method == "app.info" && Volatile.Read(ref lost)
                ? throw new IcicleError(IcicleErrorCodes.Timeout, "app.info timed out")
                : new JsonObject()),
        };
        var changedOn = new List<int>();
        var play = Play(rpc, changed: () => changedOn.Add(Environment.CurrentManagedThreadId));
        var registry = Register(play);
        var pump = new EditorTaskPump();
        var frameThread = Environment.CurrentManagedThreadId;

        CommandOutcome Run(string id)
        {
            var run = pump.RunAsync(() => registry.RunAsync(id));
            var deadline = Environment.TickCount64 + 5000;
            while (!run.IsCompleted)
            {
                pump.Drain();
                if (Environment.TickCount64 >= deadline) throw new TimeoutException($"{id} did not finish.");
                Thread.Sleep(1);
            }
            return run.Result;
        }

        Assert.True(Run("play.toggle").Ok);
        Assert.Equal(PlayState.Running, play.State);
        Assert.True(Run("play.toggle").Ok);
        Assert.Equal(PlayState.Stopped, play.State);

        // A failed clock poll stops Play from the frame, outside any command.
        Assert.True(Run("play.toggle").Ok);
        Volatile.Write(ref lost, true);
        var now = 0.0;
        var stopBy = Environment.TickCount64 + 5000;
        while (play.State != PlayState.Stopped || play.Playing)
        {
            pump.RunScoped(() => play.Frame(now += 10_000));
            pump.Drain();
            if (Environment.TickCount64 >= stopBy) throw new TimeoutException("A failed clock poll did not stop Play.");
            Thread.Sleep(1);
        }

        Assert.NotEmpty(changedOn);
        Assert.All(changedOn, thread => Assert.Equal(frameThread, thread));
    }

    [Fact]
    public async Task FailedPlayClockPollDisposesThePlayAppSoPlayCanStartAgain()
    {
        var (hosted, stalled) = (false, false);
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) =>
            {
                if (method == "host.create_app" && hosted) throw IcicleError.Conflict("appId", "App \"play\" already exists");
                if (method == "app.info" && stalled) throw new IcicleError(IcicleErrorCodes.Timeout, "app.info timed out");
                hosted = method == "host.create_app" || (hosted && method != "host.dispose_app");
                return Task.FromResult<JsonNode?>(new JsonObject());
            },
        };
        var toasts = new List<EditorToast>();
        var play = Play(rpc, toasts.Add);
        var registry = Register(play);

        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        stalled = true;
        play.Frame(100.0);
        for (var i = 0; i < 100 && play.State != PlayState.Stopped; i++)
            await Task.Delay(10);

        Assert.Equal(PlayState.Stopped, play.State);
        Assert.Contains(rpc.Calls, static c => c.Method == "host.dispose_app");
        var toast = Assert.Single(toasts);
        Assert.Equal(ToastKind.Error, toast.Kind);
        Assert.Equal("app.info timed out", toast.Detail);
        stalled = false;
        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        Assert.Equal(PlayState.Running, play.State);
    }

    [Fact]
    public async Task FailedPlayClockPollFromAnEarlierPlayDoesNotStopTheNewerPlay()
    {
        var info = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) => method == "app.info" ? info.Task : Task.FromResult<JsonNode?>(new JsonObject()),
        };
        var toasts = new List<EditorToast>();
        var play = Play(rpc, toasts.Add);
        var registry = Register(play);

        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        play.Frame(100.0);
        Assert.Contains(rpc.Calls, static c => c.Method == "app.info");
        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        Assert.Equal(PlayState.Stopped, play.State);
        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        Assert.Equal(PlayState.Running, play.State);

        info.SetException(new IcicleError(IcicleErrorCodes.Timeout, "app.info timed out"));
        await Task.Delay(100);

        Assert.Equal(PlayState.Running, play.State);
        Assert.Single(rpc.Calls, static c => c.Method == "host.dispose_app");
        Assert.Empty(toasts);
    }

    private const string MainScene = "assets/scenes/main.scene";

    /// <summary>The Scene Session of a Project whose start Scene holds <c>hero</c>.</summary>
    private static async Task<(RealAppRig Rig, SceneSession Session)> OpenAsync(Func<IRecoveryStore?> recovery)
    {
        var rig = new RealAppRig(new Dictionary<string, string>
        {
            [MainScene] = """
                format = "icicle.scene@1"

                [components]
                "icicle.Transform" = 1

                [[entities]]
                id = "hero"
                [entities.components."icicle.Transform"]
                """,
        });
        rig.Faked["host.project"] = static _ => RealAppRig.ProjectInfo(startScene: MainScene);
        var session = new SceneSession(new SceneSessionOptions(
            Project: "/home/dev/demo",
            Recovery: recovery,
            Call: rig.Main.CallAsync,
            Assets: rig.Assets,
            Undo: rig.Undo,
            CancelGestures: static () => Task.CompletedTask,
            Selection: rig.Selection,
            Toast: rig.Services.Toast,
            Rebuild: static () => { }));
        session.Register(rig.Registry);
        await rig.StartAsync();
        await rig.DoAsync(session.StartAsync);
        return (rig, session);
    }

    private static Task SpawnUndoablyAsync(RealAppRig rig, string id) => rig.DoAsync(() => rig.Undo.GroupAsync(
        static _ => "Edit",
        group => rig.Main.ApplyAsync(new JsonArray(new JsonObject { ["op"] = "spawn", ["sceneId"] = id, ["components"] = new JsonObject() }), group)));

    [Fact]
    public async Task SceneSessionTracksDirtyRecoveryAutosaveAndValidation()
    {
        Assert.True(SceneSession.IsValidScenePath(MainScene));
        Assert.False(SceneSession.IsValidScenePath("/abs/main.scene"));
        Assert.False(SceneSession.IsValidScenePath("assets/../escape.scene"));
        Assert.False(SceneSession.IsValidScenePath("assets/main.txt"));

        var recovery = new StubRecoveryStore { Text = "{\"version\":2}" };
        var (rig, session) = await OpenAsync(() => recovery);
        await using var _ = rig;
        Assert.True(session.RecoveryPending);
        Assert.Single(rig.Toasts);
        Assert.False(session.IsDirty);
        Assert.Equal(MainScene, session.State().Scene?.Path);

        await rig.RunAsync("scene.discard-recovery");
        Assert.False(session.RecoveryPending);
        Assert.Equal(1, recovery.RemoveCount);

        // An edit that is not saved is kept for recovery.
        await rig.RunAsync("scene.open", new JsonObject { ["path"] = MainScene });
        Assert.NotNull(rig.World().FindBySceneId("hero"));
        await SpawnUndoablyAsync(rig, "guest");
        Assert.True(session.IsDirty);
        rig.Run(() => session.Frame(rig.Now));
        await rig.UntilAsync(() => recovery.WriteCount == 1);
        Assert.Contains("guest", recovery.Text!, StringComparison.Ordinal);

        // The open Scene is followed to where another client moves its file.
        await rig.Main.CallAsync("asset.move", new JsonObject { ["from"] = MainScene, ["to"] = "assets/levels/intro.scene" });
        await rig.UntilAsync(() => session.State().Scene?.Path == "assets/levels/intro.scene");

        var bad = await rig.TryAsync("scene.open", new JsonObject { ["path"] = "../bad.scene" });
        Assert.False(bad.Ok);
        Assert.Equal(CommandErrorCodes.InvalidArgs, bad.Code);

        await rig.RunAsync("scene.save");
        Assert.False(session.IsDirty);
        Assert.Null(recovery.Text);
        Assert.Contains("id = \"guest\"", rig.Text("assets/levels/intro.scene"), StringComparison.Ordinal);

        await rig.RunAsync("scene.new");
        Assert.Null(session.State().Scene?.Path);
        Assert.Empty(rig.World().Roots());
    }

    [Fact]
    public async Task ASnapshotAnsweredAfterAnotherProjectOpenedIsKeptForNeither()
    {
        var (left, opened) = (new StubRecoveryStore(), new StubRecoveryStore());
        var current = left;
        var (rig, session) = await OpenAsync(() => current);
        await using var _ = rig;
        await SpawnUndoablyAsync(rig, "guest");

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hold = ("scene.save", held.Task);
        rig.Run(() => session.Frame(rig.Now));
        await rig.UntilAsync(() => rig.Sent("scene.save").Count == 1);
        current = opened;
        held.SetResult();
        await rig.SettleAsync();

        Assert.Equal(0, left.WriteCount);
        Assert.Equal(0, opened.WriteCount);
    }

    [Fact]
    public void StartScreenListsTemplatesAndExamplesApartAndCreatesFromWhatIsPickedInTheShownList()
    {
        var session = new StubProjectSession { Offered = [new("2d", IconName.Sprite), new("3d", IconName.Mesh), new("crowd", IconName.Avatar, IsExample: true), new("night-watch", IconName.Orbit, IsExample: true)] };
        var host = new StubProjectsHost(session, null);
        var controller = new ProjectController(host);
        UiNode Shown(string key) => FindKey(controller.Build(MakeBuildContext()), key)!;
        void Press(string key) => Shown(key).OnClick!(null!);
        string[] Listed() => [.. Shown("projects").Children!.Select(static row => row.Key!)];

        Assert.Equal(["2d", "3d"], Listed());
        var cube = Shown("3d");
        Assert.Equal("3D", cube.Name);
        Assert.False(string.IsNullOrWhiteSpace(FindKey(cube, "hint")!.Text!.Text));
        Assert.Equal(UiIcons.Icon(IconName.Mesh, 20), FindKey(cube, "icon")!.Icon);
        Press("3d");
        Press("create");
        Assert.Equal("""{"template":"3d","name":"my-game","location":"/home/dev"}""", host.LastArgs?.ToJsonString());

        var listHeight = Shown("projects").Style!.Height;
        Press("examples");
        Assert.Equal(["crowd", "night-watch"], Listed());
        Assert.Equal(listHeight, Shown("projects").Style!.Height); // the form below stays where it is
        Assert.True(Shown("crowd").States!.Selected);
        Press("night-watch");
        Press("create");
        Assert.Equal("""{"example":"night-watch","name":"my-game","location":"/home/dev"}""", host.LastArgs?.ToJsonString());

        Press("templates");
        Assert.True(Shown("3d").States!.Selected);
    }

    [Fact]
    public async Task AProjectThatDoesNotOpenSaysWhyAndCanBeOpenedWithThePluginsItMisses()
    {
        AppBuildError Requires(string by, string id) => new([new BuildIssue("plugin/not-turned-on", $"\"{by}\" requires \"{id}\".", id, id, Hint: "Add its table.") { TurnOn = [id] }]);
        var session = new StubProjectSession { Without = { ["icicle.physics.jolt"] = Requires("game", "icicle.physics.jolt"), ["acme.weather"] = Requires("game", "acme.weather") } };
        var host = new StubProjectsHost(session, null);
        var controller = new ProjectController(host);
        var services = new StubServices(new SelectionModel());
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), new SelectionModel());
        var registry = new EditorCommandRegistry(() => services, () => undo);
        controller.Register(registry);
        UiNode? Problem() => FindKey(controller.Build(MakeBuildContext()), "problem");
        string? Says(string key) => Problem() is { } problem && FindKey(problem, key) is { } node ? node.Text?.PlainText ?? node.Name : null;

        // A folder without a Project is told as that, and there is nothing to turn on.
        Assert.False((await registry.RunAsync("project.open", new JsonObject { ["path"] = "/home/dev/photos" })).Ok);
        Assert.Equal(("“/home/dev/photos” isn't a project.", null, null), (Says("text"), Says("reason"), Says("repair")));
        Assert.NotNull(registry.Get("project.open-turned-on")!.Enabled!(registry.CreateContext(CommandSource.Protocol, false)));

        Assert.False((await registry.RunAsync("project.open", new JsonObject { ["path"] = "/home/dev/alpha" })).Ok);
        Assert.Equal(("“alpha” can't be opened yet.", "\"game\" requires \"icicle.physics.jolt\".", "Turn On Physics and Open"), (Says("text"), Says("reason"), Says("repair")));
        Assert.Equal(["project.open-turned-on"], services.Toasts[^1].Actions!);

        // What comes up after that adds to it: the file has none of them yet.
        FindKey(Problem()!, "repair")!.OnClick!(null!);
        Assert.Equal("project.open-turned-on", host.RanCommands[^1]);
        Assert.False((await registry.RunAsync("project.open-turned-on")).Ok);
        Assert.Equal("Turn On Physics, acme.weather and Open", Says("repair"));
        Assert.Null(host.CurrentPath);

        // The folder that the Editor was started with has nothing to do with that.
        controller.Failed("/home/dev/photos");
        Assert.Equal(("“/home/dev/photos” isn't a project.", null), (Says("text"), Says("repair")));
        Assert.False((await registry.RunAsync("project.open", new JsonObject { ["path"] = "/home/dev/alpha" })).Ok);
        Assert.False((await registry.RunAsync("project.open-turned-on")).Ok);

        Assert.True((await registry.RunAsync("project.open-turned-on")).Ok);
        Assert.Equal(["icicle.physics.jolt", "acme.weather"], session.TurnedOn[^1]);
        Assert.Equal("/home/dev/alpha", host.CurrentPath);
        Assert.Null(Problem());
        Assert.Equal(services.Toasts[^1].Key, host.Dismissed[^1]);
    }

    [Fact]
    public async Task AProjectThatPluginsAloneDoNotOpenSaysWhatToDoInstead()
    {
        var session = new StubProjectSession { Without = { ["none"] = new AppBuildError([new BuildIssue("system/unregistered", "A System uses \"game.Coins\".", "game", "game.count", Hint: "Register it.")]) } };
        var controller = new ProjectController(new StubProjectsHost(session, null));
        var registry = new EditorCommandRegistry(() => new StubServices(new SelectionModel()), () => new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), new SelectionModel()));
        controller.Register(registry);

        Assert.False((await registry.RunAsync("project.open", new JsonObject { ["path"] = "/home/dev/alpha" })).Ok);
        var problem = FindKey(controller.Build(MakeBuildContext()), "problem")!;
        Assert.Equal("A System uses \"game.Coins\". Register it.", FindKey(problem, "reason")!.Text!.PlainText);
        Assert.Null(FindKey(problem, "repair"));
    }

    [Fact]
    public void StartScreenRefusesAProjectWithoutMessages()
    {
        var unnamed = new ProjectController(new StubProjectsHost(new StubProjectSession { Offered = [new("no-such-template", IconName.Mesh)] }, null));
        Assert.Throws<KeyNotFoundException>(() => unnamed.Build(MakeBuildContext()));
    }

    private static UiNode? FindKey(UiNode node, string key)
    {
        if (string.Equals(node.Key, key, StringComparison.Ordinal)) return node;
        foreach (var child in node.Children ?? [])
        {
            if (FindKey(child, key) is { } found) return found;
        }
        return null;
    }

    [Fact]
    public async Task PublishingAsksInOneWindowThatThenShowsHowFarItIs()
    {
        var ending = new TaskCompletionSource();
        var session = new StubProjectSession { Publishing = ending.Task };
        var host = new StubProjectsHost(session, null) { CurrentPath = "/home/dev/alpha" };
        var controller = new ProjectController(host);
        var services = new StubServices(new SelectionModel());
        var registry = new EditorCommandRegistry(() => services, () => new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), new SelectionModel()));
        controller.Register(registry);
        UiNode? Window() => controller.Publish.Node(MakeBuildContext(), 1200.0);
        UiNode In(params ReadOnlySpan<string> keys)
        {
            var node = Window()!;
            foreach (var key in keys) node = FindKey(node, key)!;
            return node;
        }
        void Press(params ReadOnlySpan<string> keys) => In(keys).OnClick!(default!);
        Task<CommandOutcome> Ask() => registry.RunAsync("project.publish", source: CommandSource.Menu, interactive: true);

        // Turned down, it publishes nothing.
        Assert.Null(Window());
        Assert.Equal("window", (await Ask()).Result!["prompted"]!.GetValue<string>());
        Assert.NotNull(FindKey(Window()!, "profile"));
        Press("cancel");
        Assert.Null(Window());

        await Ask();
        Press("recordings", "switch");
        Press("target", "web");
        Assert.Null(FindKey(Window()!, "profile"));
        // Only a desktop game keeps recordings.
        Assert.Null(FindKey(Window()!, "recordings"));
        Press("threads", "switch");
        Press("splash", "switch");
        In("name", "field").TextInput!.OnChange!("a/b");
        Assert.Null(In("footer", "publish").OnClick);
        In("name", "field").TextInput!.OnChange!("tale");
        Press("footer", "publish");
        await TestWait.WaitUntilAsync(() => session.Published.Count == 1);
        Assert.Equal(new PublishProjectRequest { Target = PublishTarget.Web, OutDir = "/home/dev/alpha/release", Name = "tale", WasmThreads = true, Splash = false }, session.Published[0]);

        session.Progress!.Report(new PublishProgress(PublishStep.Code, 0.25, 3, 12));
        await TestWait.WaitUntilAsync(() => controller.Publish.Progress?.Share == 0.25);
        Assert.Equal("25%", In("numbers", "share").Text!.PlainText);
        Assert.Equal("3 / 12", In("Code", "parts").Text!.PlainText);
        Assert.Equal(DimensionValue.Percent(25.0), In("bar", "done").Style!.Width);

        // Closed, it goes on.
        Press("footer", "background");
        Assert.Null(Window());
        Assert.Equal(0.25, controller.Publish.Progress?.Share);
        Assert.True((await registry.RunAsync("project.show-publish")).Ok);
        Assert.NotNull(Window());
        ending.SetResult();
        await TestWait.WaitUntilAsync(() => controller.Publish.Progress is null);
        Assert.Null(Window());
        Assert.False((await registry.RunAsync("project.show-publish")).Ok);

        // The next time it starts from what was chosen.
        await Ask();
        Assert.Equal("tale", In("name", "field").TextInput!.Value);
        Press("target", "desktop");
        Press("footer", "publish");
        await TestWait.WaitUntilAsync(() => session.Published.Count == 2);
        Assert.Equal(
            new PublishProjectRequest { Profile = PublishProfile.Split, OutDir = "/home/dev/alpha/release", Name = "tale", Splash = false, CrashRecordings = false },
            session.Published[1]);
    }

    [Fact]
    public async Task ProjectControllerRegistersItsCommandsManagesRecentsAndPublishes()
    {
        var session = new StubProjectSession();
        var prefs = new MemoryPreferences();
        var host = new StubProjectsHost(session, prefs) { CurrentPath = "/home/dev/alpha" };
        var seeded = new JsonArray();
        for (var i = 0; i < 15; i++)
            seeded.Add((JsonNode)new JsonObject { ["path"] = $"/home/dev/p{i}", ["opened"] = "2026-12-01T00:00:00Z" });
        prefs.Files[PreferenceFile.Recent] = new JsonObject { ["projects"] = seeded };

        var controller = new ProjectController(host);
        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var services = new StubServices(selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        controller.Register(registry);

        string[] expected =
        [
            "project.open",
            "project.open-recent",
            "project.open-turned-on",
            "project.new",
            "project.browse-location",
            "project.publish",
            "project.show-publish",
            "project.patch",
            "project.reveal-published",
            "project.close",
            "project.remove-recent",
        ];
        foreach (var id in expected)
            Assert.NotNull(registry.Get(id));

        await controller.LoadAsync();
        var state = controller.State();
        Assert.Equal(ProjectController.MaxRecent, state.Length);
        Assert.Equal("/home/dev/alpha", state[0].Path);
        Assert.True(state[0].Exists);
        Assert.False(state[1].Exists);

        // Create rejects invalid folder name and existing folder
        var invalidName = await registry.RunAsync("project.new", new JsonObject { ["template"] = "3d", ["name"] = "a/b" });
        Assert.False(invalidName.Ok);

        session.ExistingFolders.Add("/home/dev/taken");
        var dup = await registry.RunAsync("project.new", new JsonObject { ["template"] = "3d", ["name"] = "taken", ["location"] = "/home/dev" });
        Assert.False(dup.Ok);

        // Create succeeds and opens
        var created = await registry.RunAsync("project.new", new JsonObject { ["template"] = "2d", ["name"] = "fresh", ["location"] = "/home/dev" });
        Assert.True(created.Ok);
        Assert.Equal("/home/dev/fresh", host.CurrentPath);

        Assert.Equal("2d", session.CreatedFrom!.Slug);

        // An Example makes a Project as well; one of the two names what to copy.
        Assert.True((await registry.RunAsync("project.new", new JsonObject { ["example"] = "crowd", ["name"] = "people", ["location"] = "/home/dev" })).Ok);
        Assert.Equal(("crowd", true), (session.CreatedFrom!.Slug, session.CreatedFrom.IsExample));
        Assert.False((await registry.RunAsync("project.new", new JsonObject { ["template"] = "crowd", ["name"] = "a" })).Ok);
        Assert.False((await registry.RunAsync("project.new", new JsonObject { ["template"] = "3d", ["example"] = "crowd", ["name"] = "a" })).Ok);
        Assert.False((await registry.RunAsync("project.new", new JsonObject { ["name"] = "a" })).Ok);

        // What is not given has the default of the request.
        var pub = await registry.RunAsync("project.publish", new JsonObject { ["target"] = "web", ["outDir"] = "/tmp/out" });
        Assert.True(pub.Ok);
        Assert.Equal("web", pub.Result?["target"]?.GetValue<string>());
        Assert.Equal(new PublishProjectRequest { Target = PublishTarget.Web, OutDir = "/tmp/out", Name = "people" }, session.Published[^1]);
        Assert.True((await registry.RunAsync("project.reveal-published")).Ok);
        Assert.Equal(["/tmp/out"], session.Revealed);

        // A native project is for the tools of a phone.
        Assert.False((await registry.RunAsync("project.publish", new JsonObject { ["target"] = "android" })).Ok);
        var recorded = await registry.RunAsync("project.publish", new JsonObject { ["target"] = "web", ["crashRecordings"] = false });
        Assert.Equal("$.crashRecordings is only for desktop bundles", recorded.Message);

        var badWebSplit = await registry.RunAsync("project.publish", new JsonObject
        {
            ["target"] = "web",
            ["outDir"] = "/tmp/out-web-split",
            ["profile"] = "split",
        });
        Assert.False(badWebSplit.Ok);

        var badProfile = await registry.RunAsync("project.publish", new JsonObject
        {
            ["target"] = "web",
            ["outDir"] = "/tmp/out-bad",
            ["profile"] = "turbo",
        });
        Assert.False(badProfile.Ok);

        // Publish forwards positive 64-bit timestamp and rejects non-positive timestamp
        var pubTs = await registry.RunAsync("project.publish", new JsonObject
        {
            ["target"] = "desktop",
            ["outDir"] = "/tmp/out-ts",
            ["timestamp"] = 1_796_507_438_123L,
        });
        Assert.True(pubTs.Ok);
        Assert.Equal(1_796_507_438_123L, session.Published[^1].BuildTimestamp);
        Assert.Equal(1_796_507_438_123L, pubTs.Result?["buildTimestamp"]?.GetValue<long>());
        Assert.False((await registry.RunAsync("project.publish", new JsonObject { ["target"] = "desktop", ["outDir"] = "/tmp/out-ts0", ["timestamp"] = 0 })).Ok);

        // Patch supports incremental diff against basePath and selective asset/assembly/delete packs
        var patchDiff = await registry.RunAsync("project.patch", new JsonObject
        {
            ["basePath"] = "/tmp/base",
            ["outPath"] = "/tmp/patches",
            ["timestamp"] = 5000L,
            ["assetsOnly"] = true,
        });
        Assert.True(patchDiff.Ok);
        Assert.Equal("/tmp/base", session.Patched[^1].BasePath);
        Assert.Equal(5000L, patchDiff.Result?["buildTimestamp"]?.GetValue<long>());
        Assert.Equal("/tmp/patches/patch-5000.icpak", patchDiff.Result?["packPath"]?.GetValue<string>());
        Assert.True((await registry.RunAsync("project.reveal-published")).Ok);
        Assert.Equal("/tmp/patches", session.Revealed[^1]);

        var patchSel = await registry.RunAsync("project.patch", new JsonObject
        {
            ["outPath"] = "/tmp/sel/custom.icpak",
            ["assets"] = new JsonArray("Assets/UI/", "Assets/msg.txt"),
            ["assemblies"] = new JsonArray("Demo.Shared.dll"),
            ["delete"] = new JsonArray("Assets/old.txt", "Demo.Legacy.dll"),
            ["name"] = "Demo",
        });
        Assert.True(patchSel.Ok);
        Assert.Null(session.Patched[^1].BasePath);
        Assert.Equal(["Assets/UI/", "Assets/msg.txt"], session.Patched[^1].IncludeAssets!);
        Assert.Equal(["Demo.Shared.dll"], session.Patched[^1].IncludeAssemblies!);
        Assert.Equal(["Assets/old.txt", "Demo.Legacy.dll"], session.Patched[^1].DeleteEntries!);
        Assert.Equal(1, patchSel.Result?["updatedAssemblies"]?.GetValue<int>());
        Assert.Equal(2, patchSel.Result?["deletedEntries"]?.GetValue<int>());

        // Patch fails closed on missing base+selectors, assetsOnly+assemblies, non-positive timestamp, invalid name, and per-.cs code selections
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["outPath"] = "/tmp/p" })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["outPath"] = "/tmp/p", ["assetsOnly"] = true, ["assemblies"] = new JsonArray("Demo.Game.dll") })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["basePath"] = "/tmp/base", ["outPath"] = "/tmp/p", ["timestamp"] = 0 })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["basePath"] = "/tmp/base", ["outPath"] = "/tmp/p", ["name"] = "a/b" })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["basePath"] = "/tmp/base", ["outPath"] = "/tmp/p", ["name"] = "." })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["basePath"] = "/tmp/base", ["outPath"] = "/tmp/p", ["name"] = ".." })).Ok);
        Assert.False((await registry.RunAsync("project.publish", new JsonObject { ["target"] = "desktop", ["name"] = ".." })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["outPath"] = "/tmp/p", ["assets"] = new JsonArray("Src/Game.cs") })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["outPath"] = "/tmp/p", ["assets"] = new JsonArray("../escape.png") })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["outPath"] = "/tmp/p", ["assets"] = new JsonArray("Assets/model.glb#mesh") })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["outPath"] = "/tmp/p", ["assemblies"] = new JsonArray("Game.cs") })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["outPath"] = "/tmp/p", ["assemblies"] = new JsonArray("not-a-dll") })).Ok);
        Assert.False((await registry.RunAsync("project.patch", new JsonObject { ["outPath"] = "/tmp/p", ["delete"] = new JsonArray("Src/Game.cs") })).Ok);

        // Patch interactive Ask flow: diff mode, its like for assets alone, selective mode with live .cs/non-.dll input validators, and empty cancel
        var patchCmd = registry.Get("project.patch")!;
        Assert.NotNull(patchCmd.Ask);
        var askCtx = registry.CreateContext(CommandSource.Menu, true);

        services.PickFirstWhenUnhandled = true;
        // 1) diff mode picks base folder then output folder
        services.OnQuickPick = specObj => specObj is QuickPickSpec<string> modeSpec
            ? (true, modeSpec.Items.First(i => i.Id == "diff").Value)
            : (false, null);
        var (diffOk, diffArgs) = await patchCmd.Ask!(askCtx);
        Assert.True(diffOk);
        Assert.Equal("/home/dev", diffArgs?["basePath"]?.GetValue<string>());
        Assert.Equal("/home/dev", diffArgs?["outPath"]?.GetValue<string>());
        Assert.Null(diffArgs?["assetsOnly"]);
        services.OnQuickPick = specObj => specObj is QuickPickSpec<string> modeSpec
            ? (true, modeSpec.Items.First(i => i.Id == "assets").Value)
            : (false, null);
        var (assetsOk, assetsArgs) = await patchCmd.Ask!(askCtx);
        Assert.True(assetsOk);
        Assert.Equal("""{"basePath":"/home/dev","assetsOnly":true,"outPath":"/home/dev"}""", assetsArgs!.ToJsonString());

        // 2) selective mode validates .cs rejection in assets & non-.dll rejection in assemblies, then emits CSV arrays
        var inputStep = 0;
        Func<MessageCatalog, string>? csAssetErr = null;
        Func<MessageCatalog, string>? csAsmErr = null;
        Func<MessageCatalog, string>? badAsmErr = null;
        services.OnQuickPick = specObj => specObj is QuickPickSpec<string> modeSpec
            ? (true, modeSpec.Items.First(i => i.Id == "selective").Value)
            : (false, null);
        services.OnInputBox = spec =>
        {
            inputStep++;
            if (inputStep == 1)
            {
                csAssetErr = spec.Validate?.Invoke("Src/Game.cs");
                Assert.Null(spec.Validate?.Invoke("Assets/UI/, Assets/msg.txt"));
                return "Assets/UI/, Assets/msg.txt";
            }
            csAsmErr = spec.Validate?.Invoke("Game.cs");
            badAsmErr = spec.Validate?.Invoke("not-a-dll");
            Assert.Null(spec.Validate?.Invoke("Demo.Game.dll, Demo.Shared.dll"));
            return "Demo.Game.dll, Demo.Shared.dll";
        };
        var (selOk, selArgs) = await patchCmd.Ask!(askCtx);
        Assert.True(selOk);
        Assert.NotNull(csAssetErr);
        Assert.NotNull(csAsmErr);
        Assert.NotNull(badAsmErr);
        Assert.Equal(["Assets/UI/", "Assets/msg.txt"], selArgs!["assets"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(["Demo.Game.dll", "Demo.Shared.dll"], selArgs["assemblies"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal("/home/dev", selArgs["outPath"]?.GetValue<string>());

        // 3) selective mode with both inputs empty cancels cleanly
        services.OnInputBox = _ => "   ";
        var (emptyOk, emptyArgs) = await patchCmd.Ask!(askCtx);
        Assert.False(emptyOk);
        Assert.Null(emptyArgs);
        services.PickFirstWhenUnhandled = false;
        services.OnQuickPick = null;
        services.OnInputBox = null;

        // Remove recent & Start Screen build
        Assert.True((await registry.RunAsync("project.remove-recent", new JsonObject { ["path"] = "/home/dev/p0" })).Ok);
        Assert.DoesNotContain(controller.State(), r => r.Path == "/home/dev/p0");

        var startUi = controller.Build(MakeBuildContext());
        Assert.Equal("start", startUi.Key);

        // Close project
        Assert.True((await registry.RunAsync("project.close")).Ok);
        Assert.Null(host.CurrentPath);
        Assert.Equal(1, session.CloseCount);
    }

    [Fact]
    public async Task AppearanceControllerLoadsPersistsWarnsUnknownLanguageAndHandlesBrokenTheme()
    {
        var prefs = new MemoryPreferences();
        prefs.Themes.Add(new UserThemeFile("broken-one", "/config/themes/broken-one.toml", "not valid toml = ["));
        var toasts = new List<EditorToast>();
        var saved = new List<(string Key, JsonNode? Value)>();
        var changes = 0;

        var appearance = new AppearanceController(new AppearanceOptions(
            Save: (_, k, v, _) => { saved.Add((k, v)); return Task.FromResult(true); },
            Toast: t => toasts.Add(t),
            Changed: () => changes++,
            Preferences: prefs,
            SystemLanguages: ["zh-CN"]));

        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var services = new StubServices(selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        appearance.Register(registry);

        string[] expected =
        [
            "view.theme", "view.new-theme", "view.save-theme", "view.edit-theme", "view.delete-theme",
            "view.language", "view.density", "view.ui-scale", "view.zoom-in", "view.zoom-out",
            "view.zoom-reset", "view.reduce-motion",
        ];
        foreach (var id in expected)
            Assert.NotNull(registry.Get(id));

        await appearance.LoadAsync(new JsonObject
        {
            ["appearance"] = new JsonObject
            {
                ["language"] = "xx-NOPE",
                ["theme"] = "broken-one",
                ["density"] = "compact",
                ["uiScale"] = 1.25,
                ["reduceMotion"] = true,
            },
        });

        Assert.Equal(Density.Compact, appearance.Current.Density);
        Assert.Equal(1.25, appearance.Current.UiScale);
        Assert.True(appearance.Current.ReduceMotion);
        Assert.Equal("glacier", appearance.Theme.Id);
        Assert.Equal(2, toasts.Count);

        // Reloading same broken theme does not spam duplicate toast
        await appearance.LoadAsync();
        Assert.Equal(2, toasts.Count);

        // Zoom in / reset / language switch
        Assert.True((await registry.RunAsync("view.zoom-in")).Ok);
        Assert.Equal(1.5, appearance.Current.UiScale);
        Assert.True((await registry.RunAsync("view.zoom-reset")).Ok);
        Assert.Equal(1.0, appearance.Current.UiScale);
        Assert.True((await registry.RunAsync("view.language", new JsonObject { ["language"] = "en-US" })).Ok);
        Assert.Equal("en-US", appearance.Locale);

        // Save & delete custom theme
        var numberAsColor = new JsonObject { ["id"] = "arctic", ["colors"] = new JsonObject { ["accent"] = 7 } };
        Assert.Equal("editor.invalid_args", (await registry.RunAsync("view.save-theme", numberAsColor)).Code);
        Assert.False(prefs.WrittenThemes.ContainsKey("arctic"));
        Assert.True((await registry.RunAsync("view.save-theme", new JsonObject { ["id"] = "arctic", ["name"] = "Arctic", ["mode"] = "dark" })).Ok);
        Assert.True(prefs.WrittenThemes.ContainsKey("arctic"));
        Assert.True((await registry.RunAsync("view.delete-theme", new JsonObject { ["id"] = "arctic" })).Ok);
        Assert.Contains("arctic", prefs.DeletedThemes);
    }

    [Fact]
    public void FeedbackControllerCapsAtThreeDeduplicatesAndPausesOnHover()
    {
        var now = 0.0;
        var feedback = new FeedbackController(() => now, statusReceiptMs: 1000, toastInfoMs: 2000, toastWarningMs: 5000);

        feedback.Status(_ => "Saved");
        Assert.Equal("Saved", feedback.Receipt!(MessageCatalog.EnUs));

        // Repeat collapse within 10s
        feedback.Toast(new EditorToast(ToastKind.Info, _ => "Ping", Key: "ping"));
        now = 500.0;
        feedback.Toast(new EditorToast(ToastKind.Info, _ => "Ping", Key: "ping"));
        Assert.Single(feedback.Toasts);
        Assert.Equal(2, feedback.Toasts[0].Count);

        // Cap at 3
        feedback.Toast(new EditorToast(ToastKind.Info, _ => "B", Key: "b"));
        feedback.Toast(new EditorToast(ToastKind.Info, _ => "C", Key: "c"));
        feedback.Toast(new EditorToast(ToastKind.Error, _ => "Err", Key: "err"));
        Assert.Equal(FeedbackController.MaxToasts, feedback.Toasts.Count);
        Assert.Equal(["b", "c", "err"], feedback.Toasts.Select(t => t.Toast.Key!).ToArray());

        // Hover pauses "b" and gives 2s grace after unhover
        var bId = feedback.Toasts[0].Id;
        feedback.Hover(bId, true);
        now = 4000.0;
        Assert.True(feedback.Tick());
        Assert.Null(feedback.Receipt);
        // "c" expired, "b" hovered, "err" sticky (errors never auto-expire)
        Assert.Equal(["b", "err"], feedback.Toasts.Select(t => t.Toast.Key!).ToArray());

        feedback.Hover(bId, false);
        now = 5500.0;
        feedback.Tick();
        Assert.Contains(feedback.Toasts, t => t.Id == bId);
        now = 6100.0;
        feedback.Tick();
        Assert.DoesNotContain(feedback.Toasts, t => t.Id == bId);
        Assert.Single(feedback.Toasts);

        var stack = feedback.BuildToastStack(MakeBuildContext(), _ => null, _ => { }, () => { });
        Assert.NotNull(stack);
        Assert.Equal(UiLayer.Toast, stack!.Portal?.Layer);
    }

    [Fact]
    public async Task StatusFeedFormatsAdaptersPollsMetricsAndResetsOnReplace()
    {
        Assert.Equal("Intel UHD 630", StatusFeed.FormatAdapterName("Mesa", "intel-uhd-630-graphics", "intel", fallback: false));
        Assert.Equal("llvmpipe", StatusFeed.FormatAdapterName("llvmpipe: LLVM 19", "llvmpipe", "mesa", fallback: true));

        // One file is decoded, and two still are.
        var (first, others) = (new TaskCompletionSource(), new TaskCompletionSource());
        var slow = AssetKindDefinition.DefineAsync<byte[]>("test.slow", async (bytes, _) =>
        {
            await (Encoding.UTF8.GetString(bytes).Contains("first", StringComparison.Ordinal) ? first : others).Task;
            return bytes;
        }, [".slow"]);
        await using var rig = new RealAppRig(
            new Dictionary<string, string> { ["a.slow"] = "first = true", ["b.slow"] = "", ["c.slow"] = "" }, new PluginDefinition("test.slow", register: [slow]));
        rig.Faked["render.device_info"] = static _ => new JsonObject
        {
            ["tier"] = "high",
            ["adapter"] = new JsonObject { ["description"] = "AMD RADV", ["device"] = "amd-rx-7900-xtx", ["vendor"] = "amd", ["fallback"] = false },
        };
        rig.Faked["render.frame_stats"] = static _ => new JsonObject { ["completedFps"] = 60.0, ["tier"] = "high" };
        await rig.StartAsync();
        rig.Log.Write(LogLevel.Warn, "app", "w1");
        rig.Log.Write(LogLevel.Error, "app", "boom");
        foreach (var name in new[] { "a", "b", "c" }) await rig.Main.CallAsync("asset.load", new JsonObject { ["ref"] = $"test.slow:{name}.slow" });
        await rig.SettleAsync();
        first.SetResult();
        await rig.SettleAsync();

        var feed = new StatusFeed(rig.Main);
        await rig.DoAsync(feed.PullAsync);
        Assert.Equal(1, feed.Errors);
        Assert.Equal(1, feed.Warnings);
        Assert.Equal("boom", feed.Problem);
        Assert.Equal(new JobProgress(1, 3), feed.Jobs);
        Assert.Equal(60.0, feed.Fps);
        Assert.Equal("AMD RX 7900 XTX", feed.Gpu?.Name);

        others.SetResult();
        await rig.ReplaceAsync();
        await rig.SettleAsync();
        Assert.Equal(0, feed.Errors);
        Assert.Equal(0, feed.Warnings);
        Assert.Null(feed.Problem);
    }

    [Fact]
    public void TooltipBuildsCommandDescriptorViewAndTooltipPortal()
    {
        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var services = new StubServices(selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        var cmd = new EditorCommand("scene.save", _ => "Save Scene", (_, _) => Task.FromResult<JsonNode?>(null))
        {
            Description = _ => "Writes current scene",
            Enabled = _ => _ => "No changes",
        };
        var tip = Tooltip.CommandTooltip(cmd, MessageCatalog.EnUs, ["Ctrl+S"], registry.CreateContext(CommandSource.Button, true));
        Assert.Equal("Save Scene", tip.Title);
        Assert.Equal("Ctrl+S", tip.Shortcut);
        Assert.Equal("Writes current scene", tip.Description);
        Assert.Equal("No changes", tip.Reason);

        var ctx = MakeBuildContext();
        var portal = Tooltip.TooltipPortal(ctx.Tokens, tip, new UiAnchorTarget(10, 20));
        Assert.Equal(UiLayer.Tooltip, portal.Portal?.Layer);
        var view = Tooltip.TooltipView(ctx.Tokens, tip);
        Assert.Equal(UiRole.Tooltip, view.Role);
    }

    [Fact]
    public async Task ATooltipShowsWhatIsSaidOfAFieldInFull()
    {
        var engine = await Text.TextEngine.LoadAsync();
        var said = I18nTests.AssembleEngine().Registry.GetEntries(ComponentDefinition.Kind).Where(static c => !c.Value.IsObject)
            .SelectMany(static c => Inspector.InspectorSchema.FieldsOf(c.Value.ToJsonSchema()).Select(static f => f.Description)).OfType<string>().ToArray();
        Assert.True(said.Length > 300);

        double Height(string text, out bool cut)
        {
            var tree = new UiTree(_ => Tooltip.TooltipView(MakeBuildContext().Tokens, new UiTooltip("Field", Description: text)), width: 600, height: 400);
            tree.Build();
            tree.Layout(engine);
            var description = tree.FindKey("description")!;
            cut = tree.CutText(description) is not null;
            return description.Height;
        }

        Assert.All(said, text =>
        {
            Height(text, out var cut);
            Assert.False(cut, text);
        });
        // Only a text without end is cut.
        var line = Height("One line.", out _);
        Assert.Equal(6.0 * line, Height(string.Concat(Enumerable.Repeat("On and on. ", 100)), out var long_));
        Assert.True(long_);
    }
}
