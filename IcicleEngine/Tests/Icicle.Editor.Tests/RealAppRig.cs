using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>
/// Editor Panels on a real <c>main</c> and <c>play</c> App, driven with input events through one
/// <see cref="UiSurface"/>. Only what needs a GPU or a host is canned.
/// </summary>
internal sealed class RealAppRig : IAsyncDisposable
{
    private readonly Dictionary<string, (App App, ProtocolSend Send)> _apps = new(StringComparer.Ordinal);
    private readonly EditorTaskPump _pump = new();
    private readonly CorePanelTestHarness.PlayDriver _play;
    private readonly AppSession _game;
    private IReadOnlyList<IEditorPanel> _panels = [];

    public SelectionModel Selection { get; } = new();
    public CorePanelTestHarness.StubServices Services { get; }
    public CorePanelTestHarness.StubMenuController Menus { get; } = new();
    public EditorCommandRegistry Registry { get; }
    public AppSession Main { get; }
    public PlaySession Play => _play.Session;
    public UndoStack Undo => Main.Undo;
    public List<EditorToast> Toasts => Services.Toasts;
    public UiTree Tree { get; private set; } = null!;
    public UiSurface? Surface { get; private set; }
    public double Now { get; private set; }

    public List<(string App, string Method)> Calls { get; } = [];

    /// <summary>Awaited before the App sees a call of this method.</summary>
    public (string Method, Task Until)? Hold { get; set; }

    /// <summary>The method the App refuses.</summary>
    public string? Refused { get; set; }

    /// <summary>Answers a call in place of the App, or nothing to let the App answer.</summary>
    public Func<string, JsonObject?, JsonNode?> Canned { get; set; } = static (method, _) =>
        method.StartsWith("render.", StringComparison.Ordinal) || method.StartsWith("host.", StringComparison.Ordinal) ? new JsonObject() : null;

    public RealAppRig(params IReadOnlyList<PluginRef> plugins)
    {
        foreach (var id in new[] { "main", "play" })
        {
            var app = App.Create(new AppOptions([InspectionPlugin.Instance, .. plugins], Mode: id == "main" ? AppMode.Edit : AppMode.Play));
            _apps[id] = (app, new InspectionServer(app).CreateHandler());
        }
        Main = Session("main");
        _game = Session("play");
        _play = new CorePanelTestHarness.PlayDriver(Main, _game, () => Surface);
        Services = new CorePanelTestHarness.StubServices(Selection, (id, m, p) => (id == _game.Id ? _game : Main).CallAsync(m, p));
        Registry = new EditorCommandRegistry(() => Services.For(Play.Shown.Id), () => Play.Shown.Undo);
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

    public World World(string id = "main") => _apps[id].App.World;

    /// <summary>Starts both Apps with what <paramref name="spawn"/> puts in their Worlds.</summary>
    public async Task StartAsync(Action<World> spawn)
    {
        foreach (var (app, _) in _apps.Values)
        {
            await app.StartAsync();
            spawn(app.World);
        }
        await Main.CurrentAsync();
    }

    /// <summary>Shows <paramref name="panels"/> side by side, with one more focusable node under the key <c>elsewhere</c>.</summary>
    public void Show(params IReadOnlyList<(string Id, IEditorPanel Panel)> panels)
    {
        _panels = [.. panels.Select(static p => p.Panel)];
        foreach (var panel in _panels) panel.Register(Registry);
        var tokens = CorePanelTestHarness.DefaultTokens();
        var messages = MessageCatalog.EnUs;
        Tree = new UiTree(ui =>
        {
            var ctx = new BuildContext(tokens, messages, id => new UiTooltip(id), ui);
            return new UiNode
            {
                Key = "root",
                Style = new UiStyle { Width = 960, Height = 640, FlexDirection = FlexDirection.Column },
                Children =
                [
                    new UiNode
                    {
                        Key = "panels",
                        Style = new UiStyle { Width = 960, Height = 600, FlexDirection = FlexDirection.Row },
                        Children =
                        [
                            .. panels.Select(p => new UiNode
                            {
                                Key = p.Id,
                                Panel = p.Id,
                                Style = new UiStyle { Width = 960.0 / panels.Count, Height = 600 },
                                Children = [ui.Memo($"panel:{p.Id}", [tokens, messages, p.Panel.Version, Selection.Current, Surface?.FocusedPanel()], () => p.Panel.Build(ctx))],
                            }),
                        ],
                    },
                    new UiNode { Key = "elsewhere", Role = UiRole.Button, Focusable = true, OnClick = static _ => { }, Style = new UiStyle { Width = 960, Height = 40 } },
                ],
            };
        }, width: 960, height: 640) { CheckBoundaries = true };
        Surface = new UiSurface(Tree, new UiSurfaceOptions(Now: () => Now));
        CorePanelTestHarness.BuildTwoFrames(Tree);
    }

    private ProtocolSend Connect(string id) => async (raw, ct) =>
    {
        var request = JsonNode.Parse(raw)!.AsObject();
        var method = request["method"]!.GetValue<string>();
        Calls.Add((id, method));
        if (Hold is { } hold && hold.Method == method) await hold.Until;
        string Answer(string key, JsonNode value) => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = request["id"]?.DeepClone(),
            [key] = value,
        }.ToJsonString();
        if (Refused == method) return Answer("error", new JsonObject { ["code"] = -32000, ["message"] = "Refused by the App." });
        var given = request["params"] as JsonObject;
        if (Canned(method, given) is not { } canned) return await _apps[id].Send(raw, ct);
        try
        {
            CorePanelTestHarness.EngineSchemas.Check(method, given);
        }
        catch (IcicleError refused)
        {
            return Answer("error", new JsonObject { ["code"] = refused.Code, ["message"] = refused.Message });
        }
        return Answer("result", canned);
    };

    /// <summary>Runs Editor frames, and the Apps with them, until <paramref name="met"/>.</summary>
    public async Task UntilAsync(Func<bool> met)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (true)
        {
            await FrameAsync();
            if (met()) return;
            Assert.True(Environment.TickCount64 < deadline, "The condition was not met in time.");
        }
    }

    /// <summary>Runs enough Editor frames for everything already under way to land.</summary>
    public async Task SettleAsync()
    {
        for (var i = 0; i < 20; i++) await FrameAsync();
    }

    private async Task FrameAsync()
    {
        Now += 100.0;
        foreach (var (app, _) in _apps.Values) app.Step(0.016);
        Run(() =>
        {
            _pump.RunBackground(Main.Cache.PullAsync, "main.cache.pull");
            if (Play.Playing) _pump.RunBackground(_game.Cache.PullAsync, "game.cache.pull");
            foreach (var panel in _panels) panel.Frame(new PanelFrame(0.016, Now, Visible: true));
        });
        _pump.Drain();
        CorePanelTestHarness.BuildTwoFrames(Tree);
        Run(() => Surface!.Update());
        await Task.Delay(2);
    }

    /// <summary>Runs <paramref name="work"/> as the Editor's own thread does, so what it awaits resumes in a frame.</summary>
    public void Run(Action work) => _pump.RunScoped(work);

    public void Dispatch(HostInputEvent e) => Run(() => Surface!.Dispatch(e));

    public void Key(string key, InputModifier modifiers = InputModifier.None) =>
        Dispatch(new KeyInputEvent("main", KeyPhase.Down, key, key, Modifiers: modifiers));

    public void Type(string text) => Dispatch(new TextInputEvent("main", text));

    /// <summary>Presses and releases in the middle of the node with this key or id.</summary>
    public void Click(string node)
    {
        var at = Tree.FindKey(node) ?? Tree.FindLayout(node) ?? throw new InvalidOperationException($"No node \"{node}\".");
        foreach (var phase in new[] { PointerPhase.Down, PointerPhase.Up })
        {
            Dispatch(new PointerInputEvent(
                "main", phase, 1, at.X + at.Width / 2.0, at.Y + at.Height / 2.0, 0, phase == PointerPhase.Down ? 1 : 0));
        }
    }

    public async Task PlayAsync()
    {
        await _play.ToggleAsync(Now);
        await SettleAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (app, _) in _apps.Values) await app.DisposeAsync();
    }
}
