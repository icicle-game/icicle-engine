using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Timeline;
using Icicle.Editor.Undo;
using Icicle.Importers;
using Icicle.Nature;
using Icicle.Particles;
using Icicle.Render;
using Icicle.Render.Materials;
using Icicle.UI;
using Icicle.Vrm;

namespace Icicle.Editor.Tests;

/// <summary>
/// Editor Panels on a real <c>main</c> and <c>play</c> App whose Project is in memory, driven with input events through
/// one <see cref="UiSurface"/>. A test says which files and Entities there are; only what needs a GPU or a Host is faked.
/// </summary>
internal sealed class RealAppRig : IAsyncDisposable
{
    /// <summary>One call the Editor made.</summary>
    internal sealed record Call(string App, string Method, JsonObject? Params);

    /// <summary>The modules that draw, move or emit something, as the command line gives them to every Project.</summary>
    internal static readonly PluginRef[] EngineModules =
        [RenderPlugins.Default, AnimationPlugin.Instance, ParticlePlugin.Plugin, PlantsPlugin.Instance, VrmMaterialsPlugin.Plugin, LightmapBakePlugin.Plugin];

    // The Plugins of the engine that need no GPU.
    private static readonly PluginRef[] Core =
    [
        InspectionPlugin.Instance, TransformPlugin.Instance, AnimationPlugin.Instance, VolumePlugin.Instance,
        WorldStreamingPlugin.Instance, VrmPlugin.Instance, LogicPlugin.Instance,
    ];

    private static readonly Lazy<PluginDefinition> Declared = new(static () => Declare([]));

    // What the others declare that neither those nor the given ones have, without the Systems and methods that do.
    private static PluginDefinition Declare(IReadOnlyList<PluginRef> given)
    {
        var core = App.Assemble([.. Core, .. given]).Registry;
        var all = App.Assemble([.. Core, .. EngineModules, ImportersPlugin.Instance, .. given]).Registry;
        IEnumerable<IRegistrable> New<T>(RegistryKind<T> kind) where T : class, IIdentified =>
            all.GetEntries(kind).Where(e => core.GetEntry(kind, e.Id) is null).Select(e => kind.Define(e.Value));
        return new PluginDefinition("icicle.withoutGpu", register:
        [
            .. New(ComponentDefinition.Kind), .. New(ResourceDefinition.Kind), .. New(AssetKindDefinition.Kind), .. New(ImporterDefinition.Kind),
            .. New(MaterialMapperDefinition.Kind), .. New(ShadingModelDefinition.RegistryKind), .. New(RenderPathEntry.RegistryKind), RenderPlugin.ShadingModelsMethod, BoundsMethod.Definition,
        ]);
    }

    private readonly Dictionary<string, (App App, ProtocolSend Send)> _apps = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<PluginRef> _plugins;
    private readonly Queue<Action<double>> _frames = new();
    private readonly EditorTaskPump _pump;
    private readonly CorePanelTestHarness.PlayDriver _play;
    private IReadOnlyList<IEditorPanel> _panels = [];
    private string? _impossible;

    public MemoryAssetSource Files { get; }
    public SelectionModel Selection { get; } = new();
    public CorePanelTestHarness.StubServices Services { get; }
    public CorePanelTestHarness.StubMenuController Menus { get; } = new();
    public EditorCommandRegistry Registry { get; }
    public AppSession Main { get; }
    public AppSession Game { get; }
    public AssetCatalogue Assets { get; }
    public PlaySession Play => _play.Session;
    public CutsceneSession Cutscenes { get; }
    public UndoStack Undo => Main.Undo;
    public List<EditorToast> Toasts => Services.Toasts;
    public UiTree Tree { get; private set; } = null!;
    public UiSurface? Surface { get; private set; }
    public double Now { get; private set; }
    /// <summary>How far the clock of the Editor goes on in a frame.</summary>
    public double FrameMs { get; set; } = 100.0;
    /// <summary>Whether the Apps step before each frame; an App that does not still answers what it is asked.</summary>
    public bool Stepping { get; set; } = true;
    /// <summary>Whether the Dock shows the Panels.</summary>
    public bool Shown { get; set; } = true;
    public (double Width, double Height) Window { get; set; } = (960, 640);

    public List<Call> Calls { get; } = [];

    /// <summary>What failed in the background that the Editor does not expect to; a test that causes one takes it out.</summary>
    public List<string> Failures { get; } = [];

    /// <summary>The App answers a call of this method at once, and the Editor gets the answer only then.</summary>
    public (string Method, Task Until)? Hold { get; set; }
    /// <summary>The held answers the Editor got.</summary>
    public List<string> Late { get; } = [];

    /// <summary>The method the App refuses.</summary>
    public string? Refused { get; set; }

    /// <summary>
    /// What the GPU or the Host answers, by <c>render.*</c>, <c>lightmap.*</c> or <c>host.*</c> method: by default nothing
    /// is drawn, and what has no entry answers an empty object, or null where the method answers nothing.
    /// </summary>
    public Dictionary<string, Func<JsonObject, JsonNode?>> Faked { get; } = new(StringComparer.Ordinal)
    {
        ["render.view_info"] = static _ => ViewInfo(),
        ["render.pick"] = static _ => null,
        ["host.dispose_app"] = static _ => null,
        ["render.pick_rect"] = static _ => new JsonObject { ["entities"] = new JsonArray() },
    };

    public RealAppRig(params IReadOnlyList<PluginRef> plugins) : this([], plugins)
    {
    }

    public RealAppRig(Dictionary<string, string> files, params IReadOnlyList<PluginRef> plugins)
    {
        _pump = new EditorTaskPump(Hear);
        Files = MemoryAssetSource.FromText("test.files", files);
        _plugins = plugins;
        foreach (var id in new[] { "main", "play" }) _apps[id] = Create(id);
        Faked["host.create_app"] = given =>
        {
            if (given["history"]?.GetValue<bool>() == true) _apps["play"].App.KeepHistory();
            return new JsonObject();
        };
        Main = Session("main");
        Assets = new AssetCatalogue(Main);
        Game = Session("play");
        _play = new CorePanelTestHarness.PlayDriver(Main, Game, () => Surface);
        Services = new CorePanelTestHarness.StubServices(Selection, (id, m, p) => (id == Game.Id ? Game : Main).CallAsync(m, p));
        Registry = new EditorCommandRegistry(() => Services.For(Play.Shown.Id), () => Play.Shown.Undo);
        Cutscenes = new CutsceneSession(Main, Assets, Play.AppOf, Services.Toast, static () => { });
    }

    private void Hear(EditorAsyncFailure failure) => Failures.Add($"{failure.Context}: {failure.Exception.Message}");

    private (App App, ProtocolSend Send) Create(string id)
    {
        var app = App.Create(new AppOptions(
            [.. Core, _plugins.Count == 0 ? Declared.Value : Declare(_plugins), .. _plugins, new PluginDefinition("test.project", register: [Files])],
            new RigHost(id == "main"), Mode: id == "main" ? AppMode.Edit : AppMode.Play));
        return (app, HostMethods.ServeHost(CorePanelTestHarness.EngineSchemas.Host(Fake), new InspectionServer(app).CreateHandler()));
    }

    private async Task DriveAsync(App app)
    {
        await app.StartAsync();
        AppDriver.Start(app, _frames.Enqueue, new DriveOptions(FixedDt: 0.016));
    }

    /// <summary>Puts a new App with an empty World in the place of <c>main</c>, as a build of the Game's code does.</summary>
    public async Task ReplaceAsync()
    {
        var (left, _) = _apps["main"];
        var made = Create("main");
        await DriveAsync(made.App);
        _apps["main"] = made;
        await left.DisposeAsync();
    }

    // Follows the App as the Editor does: what changed goes to the Panels, and what is gone leaves the Selection.
    private AppSession Session(string id)
    {
        AppSession session = null!;
        return session = new AppSession(new AppSessionOptions(id, Connect, Selection, () => Now, Changed: (gone, components) =>
        {
            foreach (var panel in _panels) panel.WorldChanged(session, components);
            if (!ReferenceEquals(session, Play.Shown)) return;
            _pump.RunBackground(session.IndexAsync, "world.index");
            Selection.Prune(gone);
        }));
    }

    public StepHistory History => _apps["play"].App.History!;
    public World World(string id = "main") => _apps[id].App.World;
    public EngineLog Log => LogOf("main");
    public EngineLog LogOf(string id) => _apps[id].App.Log;

    /// <summary>The params of every call of <paramref name="method"/> the Editor made to <paramref name="app"/>.</summary>
    public IReadOnlyList<JsonObject> Sent(string method, string app = "main") =>
        [.. AllCalls().Where(c => c.App == app && c.Method == method).Select(static c => c.Params ?? [])];

    /// <summary>Every call the Editor made that is not a read: an App that waits for changes steps and draws again after each.</summary>
    public IReadOnlyList<Call> Writes => [.. AllCalls().Where(c =>
        (_apps[c.App].App.Registry.GetEntry(InspectionMethodDefinition.Kind, c.Method)?.Value is { } method
            ? InspectionEffectExtensions.CallEffect(method.Effect, method.WriteParams, c.Params)
            : CorePanelTestHarness.EngineSchemas.Effect(c.Method)) != InspectionEffect.Read)];

    // An answer another thread gave may have the Editor call from there.
    private Call[] AllCalls()
    {
        lock (Calls) return [.. Calls];
    }

    /// <summary>The text of a file of the Project.</summary>
    public string Text(string path)
    {
        Assert.True(Files.TryGetText(path, out var text), $"There is no \"{path}\".");
        return text;
    }

    /// <summary>Starts both Apps with what <paramref name="spawn"/> puts in their Worlds.</summary>
    public async Task StartAsync(Action<World>? spawn = null)
    {
        foreach (var (app, _) in _apps.Values)
        {
            await DriveAsync(app);
            spawn?.Invoke(app.World);
        }
        await Main.CurrentAsync();
        await Assets.PullAsync();
    }

    /// <summary>Puts an Entity in the World of <c>main</c>, as another client of the App would.</summary>
    public Task SpawnAsync(string id, JsonObject? components = null, string? parent = null) => SpawnAsync(Main, id, components, parent);

    public static Task SpawnAsync(AppSession app, string id, JsonObject? components = null, string? parent = null)
    {
        var ops = new JsonArray(new JsonObject { ["op"] = "spawn", ["sceneId"] = id, ["components"] = components ?? [] });
        if (parent is not null) ops.Add((JsonNode)new JsonObject { ["op"] = "reparent", ["entity"] = id, ["parent"] = parent });
        return app.CallAsync("world.apply", new JsonObject { ["ops"] = ops });
    }

    /// <summary>What one Component of an Entity of <c>main</c> holds, or null when the Entity has none.</summary>
    public async Task<JsonNode?> ComponentAsync(string entity, string component) =>
        (await Main.CallAsync("world.get_components", new JsonObject { ["entity"] = entity }))!["components"]![component];

    /// <summary>Opens <paramref name="panels"/> side by side, with one more focusable node under the key <c>elsewhere</c>.</summary>
    public void Show(params IReadOnlyList<(string Id, IEditorPanel Panel)> panels)
    {
        _panels = [.. panels.Select(static p => p.Panel)];
        foreach (var (id, panel) in panels)
        {
            panel.Register(Registry);
            // The Dock's part: here every Panel is always in front.
            Registry.Register(new EditorCommand($"panel.focus.{id}", m => id, static (_, _) => Task.FromResult<JsonNode?>(null)));
        }
        var tokens = CorePanelTestHarness.DefaultTokens();
        var messages = MessageCatalog.EnUs;
        UiNode Build(IUiBuildContext ui)
        {
            var ctx = new BuildContext(tokens, messages, id => new UiTooltip(id), ui);
            var (width, height) = Window;
            return new UiNode
            {
                Key = "root",
                Style = new UiStyle { Width = width, Height = height, FlexDirection = FlexDirection.Column },
                Children =
                [
                    new UiNode
                    {
                        Key = "panels",
                        Style = new UiStyle { Width = width, Height = height - 40, FlexDirection = FlexDirection.Row },
                        Children =
                        [
                            .. panels.Select(p => new UiNode
                            {
                                Key = p.Id,
                                Panel = p.Id,
                                Style = new UiStyle { Width = width / panels.Count, Height = height - 40 },
                                Children = [ui.Memo($"panel:{p.Id}", [tokens, messages, p.Panel.Version, Selection.Current, Surface?.FocusedPanel()], () => p.Panel.Build(ctx))],
                            }),
                        ],
                    },
                    new UiNode { Key = "elsewhere", Role = UiRole.Button, Focusable = true, OnClick = static _ => { }, Style = new UiStyle { Width = width, Height = 40 } },
                ],
            };
        }
        Tree = new UiTree(Build, width: Window.Width, height: Window.Height, scope: Run) { CheckBoundaries = true };
        Surface = new UiSurface(Tree, new UiSurfaceOptions(Now: () => Now));
        Run(() =>
        {
            foreach (var panel in _panels) _pump.RunBackground(panel.OpenedAsync, "panel.opened");
        });
        CorePanelTestHarness.BuildTwoFrames(Tree);
    }

    /// <summary>A connection to the App <paramref name="id"/>.</summary>
    public ProtocolSend Connect(string id) => async (raw, ct) =>
    {
        var request = JsonNode.Parse(raw)!.AsObject();
        var method = request["method"]!.GetValue<string>();
        var given = request["params"] as JsonObject;
        lock (Calls) Calls.Add(new Call(id, method, given));
        if (Hold is { } hold && hold.Method == method)
        {
            var held = await AnswerAsync(id, method, given, request["id"], raw, ct);
            // Goes on where the answer comes in, as a transport does, not on the frame thread that asked.
            await hold.Until.ConfigureAwait(false);
            lock (Late) Late.Add(held!);
            return held;
        }
        return await AnswerAsync(id, method, given, request["id"], raw, ct);
    };

    private async Task<string?> AnswerAsync(string id, string method, JsonObject? given, JsonNode? request, string raw, CancellationToken ct)
    {
        string Answer(string key, JsonNode? value) => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = request?.DeepClone(),
            [key] = value,
        }.ToJsonString();
        string Refuse(IcicleError refused) => Answer("error", new JsonObject
        {
            ["code"] = refused.JsonRpcCode,
            ["message"] = refused.Message,
            ["data"] = new JsonObject { ["kind"] = refused.Code },
        });
        if (Refused == method) return Refuse(new IcicleError(IcicleErrorCodes.Forbidden, "Refused by the App."));
        var (app, send) = _apps[id];
        var gpu = method.StartsWith("render.", StringComparison.Ordinal) || method.StartsWith("lightmap.", StringComparison.Ordinal);
        if (!gpu || (!Faked.ContainsKey(method) && app.Registry.GetEntry(InspectionMethodDefinition.Kind, method) is not null)) return await send(raw, ct);
        try
        {
            CorePanelTestHarness.EngineSchemas.Check(method, given);
            return Answer("result", Fake(method, given ?? []));
        }
        catch (IcicleError refused)
        {
            return Refuse(refused);
        }
    }

    private JsonNode? Fake(string method, JsonObject given)
    {
        var answer = Faked.TryGetValue(method, out var fake) ? fake(given) : new JsonObject();
        if (answer is JsonObject { Count: 0 } && CorePanelTestHarness.EngineSchemas.Mismatch(method, null) is null) answer = null;
        _impossible ??= CorePanelTestHarness.EngineSchemas.Mismatch(method, answer);
        return answer;
    }

    /// <summary>What the Host tells of a Project with its Assets in <c>assets</c>.</summary>
    public static JsonObject ProjectInfo(string code = "src", string? startScene = null) => new()
    {
        ["root"] = "/home/dev/demo",
        ["manifest"] = new ProjectManifest(ProjectManifest.CurrentFormat, "Game", "assets", code, "demo").ToJson(),
        ["baked"] = false,
        ["startScene"] = startScene,
    };

    /// <summary>What the Host tells of its Apps while only <c>main</c> runs.</summary>
    public static JsonArray HostedMain(int codeChanges, string? buildError = null) =>
        [new HostAppInfo("main", "edit", "game", "Game", "single", 1, "i1", "running", buildError, codeChanges).ToJson()];

    // One camera, 10 m in front of the origin.
    private static JsonObject ViewInfo() => new()
    {
        ["views"] = new JsonArray(new JsonObject
        {
            ["window"] = "main",
            ["kind"] = "3d",
            ["showsScene"] = true,
            ["transform"] = new JsonArray([.. TransformMath.GlobalMatrix(new Transform(
                new Vector3(0, 0, 10))).Select(static v => (JsonNode)v)]),
            ["projection"] = new JsonArray(1, 0, 0, 0, 0, 1.732, 0, 0, 0, 0, 0.0002, -1, 0, 0, 0.1, 0),
        }),
    };

    /// <summary>Runs Editor frames, and the Apps with them, until <paramref name="met"/>.</summary>
    public async Task UntilAsync(Func<bool> met)
    {
        var deadline = Environment.TickCount64 + GiveUpMs;
        while (true)
        {
            await FrameAsync();
            if (met()) return;
            if (Environment.TickCount64 < deadline) continue;
            var problems = Log.Read(0, LogLevel.Warn).Records.Select(static r => r.Message).Concat(Toasts.Select(static t => t.Detail));
            var shown = Tree.PaintList.Select(static n => n.Node.Text?.PlainText).Where(static t => !string.IsNullOrEmpty(t));
            Assert.Fail($"The condition was not met in time. {string.Join("; ", problems)}\nShown: {string.Join(" | ", shown)}");
        }
    }

    /// <summary>Runs enough Editor frames for everything already under way to land.</summary>
    public async Task SettleAsync()
    {
        for (var i = 0; i < 20; i++) await FrameAsync();
    }

    /// <summary>Gives both Apps the frame they asked for.</summary>
    public void Step(double now)
    {
        for (var due = _frames.Count; due > 0; due--) _frames.Dequeue()(now);
    }

    public async Task FrameAsync()
    {
        if (Surface is null) Show();
        Now += FrameMs;
        Assert.Null(_impossible);
        if (Stepping) Step(Now);
        Run(() =>
        {
            _pump.RunBackground(Main.Cache.PullAsync, "main.cache.pull");
            if (Play.Playing) _pump.RunBackground(Game.Cache.PullAsync, "game.cache.pull");
            Assets.Frame(Now);
            foreach (var panel in _panels) panel.Frame(new PanelFrame(0.016, Now, Shown));
        });
        _pump.Drain();
        CorePanelTestHarness.BuildTwoFrames(Tree);
        Run(() => Surface!.Update());
        await Task.Delay(2);
    }

    /// <summary>Runs <paramref name="work"/> as the Editor's own thread does, so what it awaits resumes in a frame.</summary>
    public void Run(Action work) => _pump.RunScoped(work);

    /// <summary>Runs a command as another client of the Editor does, and frames until it is done.</summary>
    public async Task<CommandOutcome> TryAsync(string command, JsonObject? args = null, CommandSource source = CommandSource.Protocol, bool interactive = false)
    {
        Task<CommandOutcome> running = null!;
        await DoAsync(() => running = Registry.RunAsync(command, args, source, interactive));
        return await running;
    }

    /// <summary>Reads the file of <paramref name="document"/>, as a Panel that shows it does.</summary>
    public Task ReadAsync<T>(AssetDocument<T> document)
    {
        Run(document.Frame);
        return UntilAsync(() =>
        {
            Run(document.Frame);
            return document.State == AssetDocumentState.Saved;
        });
    }

    /// <summary>Starts <paramref name="work"/> as the Editor's own thread does, and runs frames until it is done.</summary>
    public async Task DoAsync(Func<Task> work)
    {
        Task running = null!;
        Run(() => running = work());
        await UntilAsync(() => running.IsCompleted);
        await running;
    }

    /// <inheritdoc cref="TryAsync"/>
    public async Task<JsonNode?> RunAsync(string command, JsonObject? args = null)
    {
        var outcome = await TryAsync(command, args);
        Assert.True(outcome.Ok, $"{command}: {outcome.Message}");
        return outcome.Result;
    }

    public void Dispatch(HostInputEvent e) => Run(() => Surface!.Dispatch(e));

    public void Key(string key, InputModifier modifiers = InputModifier.None) =>
        Dispatch(new KeyInputEvent("main", KeyPhase.Down, key, key, Modifiers: modifiers));

    public void Type(string text) => Dispatch(new TextInputEvent("main", text));

    /// <summary>What the pointer does at a point of the window, with its left button.</summary>
    public void Pointer(PointerPhase phase, double x, double y, double dx = 0.0) =>
        Dispatch(new PointerInputEvent("main", phase, 1, x, y, phase == PointerPhase.Move ? -1 : 0, phase == PointerPhase.Up ? 0 : 1, Dx: dx, Dy: 0.0));

    /// <summary>Presses and releases in the middle of the node with this key or id.</summary>
    public void Click(string node)
    {
        var at = Tree.FindKey(node) ?? Tree.FindLayout(node) ?? throw new InvalidOperationException($"No node \"{node}\".");
        foreach (var phase in new[] { PointerPhase.Down, PointerPhase.Up }) Pointer(phase, at.X + at.Width / 2.0, at.Y + at.Height / 2.0);
    }

    /// <summary>Whether a command can run now.</summary>
    public bool Offers(string command) => Reason(command) is null;

    /// <summary>Why a command cannot run now, null when it can.</summary>
    public string? Reason(string command) =>
        Registry.Get(command)!.Enabled?.Invoke(Registry.CreateContext(CommandSource.Protocol, false))?.Invoke(MessageCatalog.EnUs);

    public async Task PlayAsync()
    {
        await _play.ToggleAsync(Now);
        await SettleAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (app, _) in _apps.Values) await app.DisposeAsync();
        Assert.Null(_impossible);
        // What failed since the last frame is still with the pump.
        _pump.DrainFailures(Hear);
        Assert.Empty(Failures);
    }

    private sealed class RigHost(bool assignIds) : IHost
    {
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
        public bool AssignIds => assignIds;
    }
}

internal static class TestFiles
{
    // Three keys of one Channel and two of the other.
    private static readonly float[] Keys = [0, .5f, 1, /* moves */ 0, 0, 0, 1, 2, 3, 4, 5, 6, /* at */ 0, 1, /* grows */ 1, 1, 1, 2, 2, 2];

    /// <summary>A glTF model, <c>Rig</c>, whose <c>Bone</c> moves and grows with the clip <c>Wave</c>.</summary>
    public static string WavingModel { get; } = $$"""
        {
          "asset": { "version": "2.0" },
          "scene": 0, "scenes": [{ "nodes": [0] }], "nodes": [{ "name": "Rig", "children": [1] }, { "name": "Bone" }],
          "animations": [{
            "name": "Wave",
            "samplers": [{ "input": 0, "output": 1 }, { "input": 2, "output": 3 }],
            "channels": [
              { "sampler": 0, "target": { "node": 1, "path": "translation" } },
              { "sampler": 1, "target": { "node": 1, "path": "scale" } }
            ]
          }],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "SCALAR", "min": [0], "max": [1] },
            { "bufferView": 0, "byteOffset": 12, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 0, "byteOffset": 48, "componentType": 5126, "count": 2, "type": "SCALAR", "min": [0], "max": [1] },
            { "bufferView": 0, "byteOffset": 56, "componentType": 5126, "count": 2, "type": "VEC3" }
          ],
          "bufferViews": [{ "buffer": 0, "byteLength": 80 }],
          "buffers": [{ "byteLength": 80, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(MemoryMarshal.AsBytes(Keys.AsSpan()))}}" }]
        }
        """;
}
