using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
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

    private sealed class StubCatalogue : IAssetCatalogue
    {
        private readonly Dictionary<string, AssetEntrySummary> _byPath = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _refToPath = new(StringComparer.Ordinal);
        private readonly List<Action> _listeners = [];

        public void Add(string path, string kind, string? id = null)
        {
            _byPath[path] = new AssetEntrySummary(path, kind);
            _refToPath[$"{kind}:{id ?? path}"] = path;
        }

        public void Move(string reference, string newPath, string kind)
        {
            _refToPath[reference] = newPath;
            _byPath[newPath] = new AssetEntrySummary(newPath, kind);
            foreach (var l in _listeners) l();
        }

        public Task PullAsync() => Task.CompletedTask;
        public string? RefOf(string kind, string path) =>
            _refToPath.FirstOrDefault(kv => string.Equals(kv.Value, path, StringComparison.Ordinal) && kv.Key.StartsWith(kind + ":", StringComparison.Ordinal)).Key;
        public string? PathOf(string reference) => _refToPath.GetValueOrDefault(reference);
        public string NameOf(string path) => Paths.BaseName(path);
        public string? IdOf(string path) => null;
        public (string Stem, string Extension) Split(string path)
        {
            var dot = path.LastIndexOf('.');
            return dot > 0 ? (path[..dot], path[dot..]) : (path, string.Empty);
        }
        public ShownAsset Shown(string reference) => new(Paths.BaseName(PathOf(reference) ?? reference));
        public AssetEntrySummary? AssetOf(string path) => _byPath.GetValueOrDefault(path);
        public AssetKindLook LookOf(string kind, DesignTokens? tokens = null) =>
            new(IconName.File, UiColor.White, kind);
        public IReadOnlyList<QuickPickItem<JsonObject>> Items(string kind) => [];
        public void OnChanged(Action listener) => _listeners.Add(listener);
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

        public Task<bool> WriteSettingsAsync(JsonObject doc, PreferenceFile file)
        {
            Files[file] = (JsonObject)doc.DeepClone();
            return Task.FromResult(true);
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
        public IReadOnlyList<ProjectTemplate> Templates { get; init; } = [new("3d", IconName.Mesh), new("2d", IconName.Sprite), new("particles", IconName.Vfx)];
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

        public Task<OpenedProject> OpenAsync(string dir) =>
            ValidProjects.Contains(dir)
                ? Task.FromResult(new OpenedProject(dir))
                : Task.FromException<OpenedProject>(new InvalidOperationException($"Not a project: {dir}"));

        public Task<string?> CreateAsync(NewProject project)
        {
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

        public Task<PublishProjectResult> PublishAsync(PublishProjectRequest request)
        {
            Published.Add(request);
            return Task.FromResult(new PublishProjectResult(request.Target, request.OutDir, $"{request.OutDir}/game", 7, request.Timestamp));
        }

        public Task<PatchProjectResult> PatchAsync(PatchProjectRequest request)
        {
            Patched.Add(request);
            var ts = request.Timestamp ?? 9001L;
            var packPath = request.OutPath.EndsWith(".icpak", StringComparison.OrdinalIgnoreCase)
                ? request.OutPath
                : $"{request.OutPath}/patch-{ts}.icpak";
            return Task.FromResult(new PatchProjectResult(ts, packPath, 1, 2, request.Delete?.Count ?? 0, request.Assemblies?.Count ?? 0, 3));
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
        public void Run(string commandId, JsonObject? args = null) => RanCommands.Add(commandId);
        public void Rebuild() => RebuildCount++;
        public List<EditorToast> Toasts { get; } = [];
        public void Toast(EditorToast toast) => Toasts.Add(toast);
        public Func<DateTimeOffset>? Clock => () => new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    }

    private static ProtocolSend RpcHandler(Func<string, JsonObject?, JsonNode?> handle) =>
        (request, _) =>
        {
            var parsed = JsonNode.Parse(request)!.AsObject();
            var id = parsed["id"]?.DeepClone();
            var method = parsed["method"]!.GetValue<string>();
            var p = parsed["params"] as JsonObject;
            JsonObject response;
            try
            {
                CorePanelTestHarness.EngineSchemas.Check(method, p);
                var result = handle(method, p);
                response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
            }
            catch (IcicleError ie)
            {
                response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = -32000, ["message"] = ie.Message, ["data"] = new JsonObject { ["kind"] = ie.Code } },
                };
            }
            return Task.FromResult<string?>(response.ToJsonString());
        };

    private static BuildContext MakeBuildContext()
    {
        var tokens = DesignTokens.Resolve(UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!, Density.Default);
        return new BuildContext(tokens, MessageCatalog.EnUs, id => new UiTooltip(id));
    }

    [Fact]
    public async Task PlaySessionLifecycleStartPauseStepResumeStopAndClockPoll()
    {
        var now = 0.0;
        var calls = new List<(string App, string Method)>();
        var simTime = 1.5;
        var simFrame = 42L;
        var selection = new SelectionModel();
        AppSession MakeApp(string id) => new(new AppSessionOptions(
            Id: id,
            Connect: app => RpcHandler((method, _) =>
            {
                calls.Add((app, method));
                return method switch
                {
                    "scene.save" => new JsonObject { ["scene"] = new JsonObject { ["version"] = 2 } },
                    "app.info" => new JsonObject { ["paused"] = false, ["time"] = simTime, ["frame"] = simFrame },
                    "time.step" => new JsonObject { ["time"] = 1.52, ["frame"] = 43L },
                    _ => new JsonObject(),
                };
            }),
            Selection: selection,
            Now: () => now));

        var main = MakeApp("main");
        var game = MakeApp(PlaySession.PlayApp);
        var saved = new List<(string Table, string Key, JsonNode? Value)>();
        var told = new List<string>();
        var play = new PlaySession(new PlaySessionOptions(
            Main: main,
            Game: game,
            Save: (t, k, v, _) => { saved.Add((t, k, v)); return Task.FromResult(true); },
            Changed: () => { },
            Leaving: () => Task.CompletedTask));
        play.OnEntered(() => told.Add($"entered:{play.Shown.Id}:{play.AppOf("#7").Id}:{play.AppOf("hero").Id}"));
        play.OnLeft(() => told.Add($"left:{play.Shown.Id}:{play.AppOf("#7").Id}"));

        var services = new StubServices(selection);
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        play.Register(registry);

        Assert.Equal(PlayState.Stopped, play.State);
        Assert.Equal(PlayState.Stopped, play.ShownState);
        Assert.False((await registry.RunAsync("play.pause")).Ok);

        // Configure focusGameView
        play.Configure(new JsonObject { ["play"] = new JsonObject { ["focusGameView"] = false } });
        Assert.False(play.FocusGameView);
        Assert.True((await registry.RunAsync("play.toggle-focus-game-view", new JsonObject { ["enabled"] = true })).Ok);
        Assert.True(play.FocusGameView);
        Assert.Single(saved);

        // Start: the Editor shows the Play App, and numbered ids name its Entities, only from the next frame.
        var startOut = await registry.RunAsync("play.toggle");
        Assert.True(startOut.Ok);
        Assert.Equal(PlayState.Running, play.State);
        Assert.Equal(PlayState.Stopped, play.ShownState);
        Assert.Empty(told);
        Assert.Same(main, play.Shown);
        Assert.Same(main, play.AppOf("#7"));
        Assert.Contains(calls, c => c.Method == "host.create_app");

        // Clock poll at 100ms
        play.Frame(100.0);
        Assert.Equal(["entered:play:play:main"], told);
        Assert.True(play.Playing);
        Assert.Equal(PlayState.Running, play.ShownState);
        await Task.Delay(20);
        Assert.Equal(1.5, play.Clock.Time, 3);
        Assert.Equal(42L, play.Clock.Frame);

        // Pause -> Step -> Resume -> Stop
        Assert.True((await registry.RunAsync("play.pause")).Ok);
        Assert.Equal(PlayState.Paused, play.State);
        Assert.Equal(PlayState.Paused, play.ShownState);
        Assert.True((await registry.RunAsync("play.step")).Ok);
        Assert.True((await registry.RunAsync("play.pause")).Ok);
        Assert.Equal(PlayState.Running, play.State);

        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        Assert.Equal(PlayState.Stopped, play.State);
        Assert.Equal(PlayState.Running, play.ShownState);
        Assert.Contains(calls, c => c.Method == "host.dispose_app");

        // A stop and a start between two frames are both told, in order.
        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        Assert.Single(told);
        play.Frame(1000.0);
        Assert.Equal(["entered:play:play:main", "left:main:main", "entered:play:play:main"], told);
        Assert.Same(game, play.Shown);
    }

    [Fact]
    public void PlayStartsAndStopsOnTheThreadThatDrainsTheTaskPumpEvenWhenRepliesArriveElsewhere()
    {
        var selection = new SelectionModel();
        var lost = false;
        AppSession MakeApp(string id) => new(new AppSessionOptions(
            Id: id,
            Connect: _ => (request, ct) => Task.Run(() => RpcHandler((method, _) =>
                method == "app.info" && Volatile.Read(ref lost)
                    ? throw new IcicleError(IcicleErrorCodes.Timeout, "app.info timed out")
                    : new JsonObject())(request, ct)),
            Selection: selection,
            Now: () => 0.0));
        var changedOn = new List<int>();
        var play = new PlaySession(new PlaySessionOptions(
            Main: MakeApp("main"),
            Game: MakeApp(PlaySession.PlayApp),
            Save: static (_, _, _, _) => Task.FromResult(true),
            Changed: () => changedOn.Add(Environment.CurrentManagedThreadId),
            Leaving: static () => Task.CompletedTask));
        var services = new StubServices(selection);
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        play.Register(registry);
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
        var calls = new List<string>();
        var hosted = false;
        var stalled = false;
        var toasts = new List<EditorToast>();
        var selection = new SelectionModel();
        AppSession MakeApp(string id) => new(new AppSessionOptions(
            Id: id,
            Connect: _ => RpcHandler((method, _) =>
            {
                calls.Add(method);
                switch (method)
                {
                    case "host.create_app":
                        if (hosted) throw IcicleError.Conflict("appId", "App \"play\" already exists");
                        hosted = true;
                        return new JsonObject();
                    case "host.dispose_app":
                        hosted = false;
                        return new JsonObject();
                    case "app.info":
                        if (stalled) throw new IcicleError(IcicleErrorCodes.Timeout, "app.info timed out");
                        return new JsonObject { ["paused"] = false, ["time"] = 1.0, ["frame"] = 60L };
                    default:
                        return new JsonObject();
                }
            }),
            Selection: selection,
            Now: () => 0.0));

        var play = new PlaySession(new PlaySessionOptions(
            Main: MakeApp("main"),
            Game: MakeApp(PlaySession.PlayApp),
            Save: (_, _, _, _) => Task.FromResult(true),
            Changed: () => { },
            Leaving: () => Task.CompletedTask,
            Toast: toasts.Add));
        var registry = new EditorCommandRegistry(() => new StubServices(selection), () => new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection));
        play.Register(registry);

        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        stalled = true;
        play.Frame(100.0);
        for (var i = 0; i < 100 && play.State != PlayState.Stopped; i++)
            await Task.Delay(10);

        Assert.Equal(PlayState.Stopped, play.State);
        Assert.Contains("host.dispose_app", calls);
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
        var calls = new List<string>();
        var pendingInfo = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var infoId = (JsonNode?)null;
        var selection = new SelectionModel();
        AppSession MakeApp(string id) => new(new AppSessionOptions(
            Id: id,
            Connect: _ => (request, _) =>
            {
                var parsed = JsonNode.Parse(request)!.AsObject();
                var method = parsed["method"]!.GetValue<string>();
                calls.Add(method);
                if (method == "app.info")
                {
                    infoId = parsed["id"]?.DeepClone();
                    return pendingInfo.Task;
                }
                return Task.FromResult<string?>(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = parsed["id"]?.DeepClone(), ["result"] = new JsonObject() }.ToJsonString());
            },
            Selection: selection,
            Now: () => 0.0));

        var toasts = new List<EditorToast>();
        var play = new PlaySession(new PlaySessionOptions(
            Main: MakeApp("main"),
            Game: MakeApp(PlaySession.PlayApp),
            Save: (_, _, _, _) => Task.FromResult(true),
            Changed: () => { },
            Leaving: () => Task.CompletedTask,
            Toast: toasts.Add));
        var registry = new EditorCommandRegistry(() => new StubServices(selection), () => new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection));
        play.Register(registry);

        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        play.Frame(100.0);
        Assert.Contains("app.info", calls);
        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        Assert.Equal(PlayState.Stopped, play.State);
        Assert.True((await registry.RunAsync("play.toggle")).Ok);
        Assert.Equal(PlayState.Running, play.State);

        pendingInfo.SetResult(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = infoId,
            ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "app.info timed out", ["data"] = new JsonObject { ["kind"] = IcicleErrorCodes.Timeout } },
        }.ToJsonString());
        await Task.Delay(100);

        Assert.Equal(PlayState.Running, play.State);
        Assert.Single(calls, c => c == "host.dispose_app");
        Assert.Empty(toasts);
    }

    [Fact]
    public async Task SceneSessionTracksDirtyRecoveryAutosaveAndValidation()
    {
        Assert.True(SceneSession.IsValidScenePath("assets/scenes/main.scene"));
        Assert.False(SceneSession.IsValidScenePath("/abs/main.scene"));
        Assert.False(SceneSession.IsValidScenePath("assets/../escape.scene"));
        Assert.False(SceneSession.IsValidScenePath("assets/main.txt"));

        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var catalogue = new StubCatalogue();
        catalogue.Add("assets/scenes/main.scene", SceneSession.SceneKind, "scn-1");
        var recovery = new StubRecoveryStore { Text = "{\"version\":2}" };
        var toasts = new List<EditorToast>();
        var savedPaths = new List<string?>();

        Task<JsonNode?> Call(string method, JsonObject? p)
        {
            if (method == "host.project")
                return Task.FromResult<JsonNode?>(new JsonObject { ["assets"] = "assets", ["startScenePath"] = "assets/scenes/main.scene" });
            if (method == "scene.save")
            {
                var path = p?["path"]?.GetValue<string>();
                savedPaths.Add(path);
                return Task.FromResult<JsonNode?>(new JsonObject { ["scene"] = new JsonObject { ["version"] = 2 } });
            }
            return Task.FromResult<JsonNode?>(new JsonObject());
        }

        var session = new SceneSession(new SceneSessionOptions(
            Project: "/home/dev/demo",
            Recovery: recovery,
            Call: Call,
            Assets: catalogue,
            Undo: undo,
            CancelGestures: () => Task.CompletedTask,
            Selection: selection,
            Toast: t => toasts.Add(t),
            Rebuild: () => { }));

        var services = new StubServices(selection, Call);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        session.Register(registry);

        await session.StartAsync();
        Assert.True(session.RecoveryPending);
        Assert.Single(toasts);
        Assert.False(session.IsDirty);
        Assert.Equal("assets/scenes/main.scene", session.State().Scene?.Path);

        // Discard recovery
        Assert.True((await registry.RunAsync("scene.discard-recovery")).Ok);
        Assert.False(session.RecoveryPending);
        Assert.Equal(1, recovery.RemoveCount);

        // Make undo stack dirty and trigger 2s recovery autosave
        await undo.GroupAsync(_ => "Edit", r =>
        {
            r.Record(UndoWrite.FromInverse([new JsonObject { ["op"] = "noop" }]));
            return Task.CompletedTask;
        });
        Assert.True(session.IsDirty);
        session.Frame(0.0);
        await Task.Delay(20);
        Assert.Equal(1, recovery.WriteCount);

        // External move tracking updates open scene path
        catalogue.Move($"{SceneSession.SceneKind}:scn-1", "assets/levels/intro.scene", SceneSession.SceneKind);
        Assert.Equal("assets/levels/intro.scene", session.State().Scene?.Path);

        // Invalid path rejected by scene.open
        var bad = await registry.RunAsync("scene.open", new JsonObject { ["path"] = "../bad.scene" });
        Assert.False(bad.Ok);
        Assert.Equal(CommandErrorCodes.InvalidArgs, bad.Code);

        // Save clears dirty flag and removes recovery
        Assert.True((await registry.RunAsync("scene.save")).Ok);
        Assert.False(session.IsDirty);
        Assert.Contains("assets/levels/intro.scene", savedPaths);

        // Scene new clears path
        Assert.True((await registry.RunAsync("scene.new")).Ok);
        Assert.Null(session.State().Scene?.Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectControllerKeepsAnUnreadableRecentFileUntouchedAndToastsWhy(bool io)
    {
        var prefs = new MemoryPreferences();
        Exception error = io
            ? new IOException("The process cannot access the file because it is being used by another process.")
            : new TomlSyntaxError(3, 9, "unterminated string");
        prefs.Unreadable[PreferenceFile.Recent] = error;
        var host = new StubProjectsHost(new StubProjectSession(), prefs) { CurrentPath = "/home/dev/alpha" };
        var controller = new ProjectController(host);
        var reported = new List<EditorAsyncFailure>();
        var pump = new EditorTaskPump(reported.Add);

        Task loading = Task.CompletedTask;
        pump.RunScoped(() => loading = controller.LoadAsync());
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!loading.IsCompleted && DateTime.UtcNow < deadline)
        {
            pump.Drain();
            await Task.Delay(5);
        }
        await loading;
        pump.Drain();

        Assert.False(prefs.Files.ContainsKey(PreferenceFile.Recent));
        Assert.Equal("/home/dev/alpha", Assert.Single(controller.State()).Path);
        Assert.Empty(reported);
        var toast = Assert.Single(host.Toasts);
        Assert.Equal(ToastKind.Error, toast.Kind);
        Assert.Equal(MessageCatalog.EnUs.Get(I18nKeys.SettingsRecentUnreadable), toast.Text(MessageCatalog.EnUs));
        Assert.Equal(error.Message, toast.Detail);
    }

    [Fact]
    public void StartScreenShowsEachOfferedTemplateWithItsLocalizedNameHintAndIcon()
    {
        var session = new StubProjectSession { Templates = [new("world-streaming", IconName.Orbit), new("3d", IconName.Mesh)] };
        var controller = new ProjectController(new StubProjectsHost(session, null));

        var ui = controller.Build(MakeBuildContext());

        var streaming = FindKey(ui, "world-streaming")!;
        Assert.Equal("World Streaming", streaming.Name);
        Assert.Equal("Scene Overrides, Scene Variants and budgeted Sub-Scene streaming", FindKey(streaming, "hint")!.Text!.Text);
        Assert.Equal(UiIcons.Icon(IconName.Orbit, 20), FindKey(streaming, "icon")!.Icon);
        var cube = FindKey(ui, "3d")!;
        Assert.Equal("3D", cube.Name);
        Assert.Equal("Lit scene, camera, cube", FindKey(cube, "hint")!.Text!.Text);
        Assert.Equal(UiIcons.Icon(IconName.Mesh, 20), FindKey(cube, "icon")!.Icon);
    }

    [Fact]
    public void StartScreenRefusesATemplateWithoutMessages()
    {
        var unnamed = new ProjectController(new StubProjectsHost(new StubProjectSession { Templates = [new("no-such-template", IconName.Mesh)] }, null));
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
    public async Task ProjectControllerRegistersEightCommandsManagesRecentsAndPublishes()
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
            "project.new",
            "project.browse-location",
            "project.publish",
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

        // Publish + reveal (default optional args stay null for backward compatibility)
        var pub = await registry.RunAsync("project.publish", new JsonObject { ["target"] = "web", ["outDir"] = "/tmp/out", ["name"] = "fresh" });
        Assert.True(pub.Ok);
        Assert.Equal("web", pub.Result?["target"]?.GetValue<string>());
        Assert.Null(session.Published[^1].Profile);
        Assert.Null(session.Published[^1].WasmThreads);
        Assert.Null(session.Published[^1].IncludeFonts);
        Assert.True((await registry.RunAsync("project.reveal-published")).Ok);
        Assert.Equal(["/tmp/out"], session.Revealed);

        // Publish forwards optional profile, wasmThreads, includeFonts and rejects unknown profile values
        var pubOpts = await registry.RunAsync("project.publish", new JsonObject
        {
            ["target"] = "web",
            ["outDir"] = "/tmp/out-mt",
            ["name"] = "fresh",
            ["profile"] = "aot",
            ["wasmThreads"] = true,
            ["includeFonts"] = true,
        });
        Assert.True(pubOpts.Ok);
        Assert.Equal("aot", session.Published[^1].Profile);
        Assert.True(session.Published[^1].WasmThreads);
        Assert.True(session.Published[^1].IncludeFonts);

        var oldThreads = await registry.RunAsync("project.publish", new JsonObject
        {
            ["target"] = "web",
            ["outDir"] = "/tmp/out-old-threads",
            ["threads"] = true,
        });
        Assert.False(oldThreads.Ok);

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
        Assert.Equal(1_796_507_438_123L, session.Published[^1].Timestamp);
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
        Assert.Equal(["Assets/UI/", "Assets/msg.txt"], session.Patched[^1].Assets!);
        Assert.Equal(["Demo.Shared.dll"], session.Patched[^1].Assemblies!);
        Assert.Equal(["Assets/old.txt", "Demo.Legacy.dll"], session.Patched[^1].Delete!);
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

        // Patch interactive Ask flow: diff mode, selective mode with live .cs/non-.dll input validators, and empty cancel
        var patchCmd = registry.Get("project.patch")!;
        Assert.NotNull(patchCmd.Ask);
        var askCtx = registry.CreateContext(CommandSource.Menu, true);

        services.PickFirstWhenUnhandled = true;
        services.OnInputBox = spec => spec.Value;
        var publish = registry.Get("project.publish")!.Ask!;
        var (desktopOk, desktopArgs) = await publish(askCtx);
        Assert.True(desktopOk);
        Assert.Equal("desktop", desktopArgs!["target"]!.GetValue<string>());
        Assert.Equal("split", desktopArgs["profile"]?.GetValue<string>());
        services.OnQuickPick = spec => spec is QuickPickSpec<string> modes
            ? (true, modes.Items.Single(i => i.Id == "aot").Value) : (false, null);
        var (_, nativeArgs) = await publish(askCtx);
        Assert.Equal("aot", nativeArgs!["profile"]!.GetValue<string>());
        services.OnQuickPick = spec => spec is QuickPickSpec<PublishTarget> targets
            ? (true, targets.Items.Single(i => i.Id == "web").Value) : (false, null);
        var (_, webArgs) = await publish(askCtx);
        Assert.Equal("web", webArgs!["target"]!.GetValue<string>());
        Assert.Equal("aot", webArgs["profile"]!.GetValue<string>());
        services.OnInputBox = null;

        // 1) diff mode picks base folder then output folder
        services.OnQuickPick = specObj => specObj is QuickPickSpec<string> modeSpec
            ? (true, modeSpec.Items.First(i => i.Id == "diff").Value)
            : (false, null);
        var (diffOk, diffArgs) = await patchCmd.Ask!(askCtx);
        Assert.True(diffOk);
        Assert.Equal("/home/dev", diffArgs?["basePath"]?.GetValue<string>());
        Assert.Equal("/home/dev", diffArgs?["outPath"]?.GetValue<string>());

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

        var instance = "i1";
        var selection = new SelectionModel();
        var app = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => RpcHandler((method, _) => method switch
            {
                "app.info" => new JsonObject { ["instance"] = instance },
                "world.changes" => new JsonObject { ["cursor"] = "1.0", ["structural"] = new JsonArray(), ["changed"] = new JsonArray() },
                "world.hierarchy" => new JsonObject { ["entities"] = new JsonArray() },
                "log.read" => new JsonObject
                {
                    ["cursor"] = 2,
                    ["records"] = new JsonArray(
                        (JsonNode)new JsonObject { ["frame"] = 1, ["level"] = "warn", ["source"] = "app", ["msg"] = "w1" },
                        (JsonNode)new JsonObject { ["frame"] = 2, ["level"] = "error", ["source"] = "app", ["msg"] = "boom" }),
                },
                "asset.jobs" => new JsonObject { ["importing"] = 1, ["baking"] = 1, ["done"] = 3 },
                "render.device_info" => new JsonObject
                {
                    ["tier"] = "high",
                    ["adapter"] = new JsonObject { ["description"] = "AMD RADV", ["device"] = "amd-rx-7900-xtx", ["vendor"] = "amd", ["fallback"] = false },
                },
                "render.frame_stats" => new JsonObject { ["completedFps"] = 60.0, ["tier"] = "high" },
                "render.view_info" => new JsonObject
                {
                    ["views"] = new JsonArray((JsonNode)new JsonObject
                    {
                        ["window"] = "main",
                        ["upscaler"] = new JsonObject { ["backend"] = "tsr", ["renderScale"] = 0.67 },
                    }),
                    ["windows"] = new JsonArray((JsonNode)new JsonObject
                    {
                        ["id"] = "main",
                        ["upscaling"] = new JsonObject { ["enabled"] = true, ["backend"] = "tsr", ["quality"] = "quality" },
                    }),
                },
                _ => new JsonObject(),
            }),
            Selection: selection,
            Now: () => 1000.0));

        var feed = new StatusFeed(app);
        await app.Cache.PullAsync();
        await feed.PullAsync();
        Assert.Equal(1, feed.Errors);
        Assert.Equal(1, feed.Warnings);
        Assert.Equal("boom", feed.Problem);
        Assert.Equal(new JobProgress(3, 5), feed.Jobs);
        Assert.Equal(60.0, feed.Fps);
        Assert.Equal("AMD RX 7900 XTX", feed.Gpu?.Name);
        Assert.Equal("tsr", feed.Upscaler?.Backend);

        // Replacing app clears log counters
        instance = "i2";
        await app.Cache.PullAsync();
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
}
