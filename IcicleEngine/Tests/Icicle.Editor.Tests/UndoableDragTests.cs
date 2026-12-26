using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.Inspector;
using Icicle.Editor.Selection;
using Icicle.Editor.Timeline;
using Icicle.Editor.Undo;
using Icicle.Editor.Viewport;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>The gizmo, Timeline keys and Inspector number fields, dragged with the pointer against real Apps.</summary>
public sealed class UndoableDragTests
{
    private const string ClipPath = "anims/walk.anim";
    private const string ClipText =
        """
        duration = 2.0
        targetPaths = { 0 = "Root" }

        [[channels]]
        target = 0
        path = "translation"
        interpolation = "linear"
        times = [0.0, 0.5, 2.0]
        values = [0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 2.0, 0.0]
        """;

    /// <summary>One Panel on a real <c>main</c> and <c>play</c> App; only <c>render.*</c>, <c>host.*</c> and <c>asset.read</c> are canned.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _owner;
        private readonly Dictionary<string, (App App, ProtocolSend Send)> _apps = new(StringComparer.Ordinal);
        private readonly MemoryAssetSource _files =
            MemoryAssetSource.FromText("test.files", new Dictionary<string, string> { [ClipPath] = ClipText });
        private readonly EditorTaskPump _pump = new();
        private readonly CorePanelTestHarness.PlayDriver _play;
        private readonly CorePanelTestHarness.StubServices _services;
        private readonly EditorCommandRegistry _registry;
        private readonly IEditorPanel _panel;
        private readonly AppSession _main;
        private UiTree? _tree;
        private UiSurface? _surface;
        private double _now;
        private (double X, double Y) _at;

        public List<(string App, string Method)> Calls { get; } = [];
        public int LiveWrites => Calls.Count(c => c.Method == LiveMethod);
        public bool GizmoShown { get; private set; }
        public SelectionModel Selection { get; } = new();
        public UndoStack Undo => _main.Undo;
        public List<EditorToast> Toasts => _services.Toasts;

        /// <summary>Awaited before the App sees a call of this method.</summary>
        public (string Method, Task Until)? Hold { get; set; }

        /// <summary>The method the App refuses.</summary>
        public string? Refused { get; set; }

        public string LiveMethod => _owner == "timeline" ? "asset.preview" : "world.apply";
        public string FinalMethod => _owner == "timeline" ? "asset.write" : "world.apply";

        private Rig(string owner)
        {
            _owner = owner;
            foreach (var id in new[] { "main", "play" })
            {
                var app = App.Create(new AppOptions(Plugins:
                [
                    InspectionPlugin.Instance,
                    AnimationPlugin.Instance,
                    new PluginDefinition("test.files", register: [_files]),
                ]));
                _apps[id] = (app, new InspectionServer(app).CreateHandler());
            }
            _main = new AppSession(new AppSessionOptions("main", Connect, Selection, () => _now));
            var game = new AppSession(new AppSessionOptions("play", Connect, Selection, () => _now));
            _play = new CorePanelTestHarness.PlayDriver(_main, game);
            _services = new CorePanelTestHarness.StubServices(Selection, (_, m, p) => _main.CallAsync(m, p));
            var registry = new EditorCommandRegistry(() => _services, () => _main.Undo);
            var menus = new CorePanelTestHarness.StubMenuController();
            new EntityCommands(new EntityCommandOptions(
                () => _main, () => _surface, menus, () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))))).Register(registry);
            switch (owner)
            {
                case "gizmo":
                    _panel = new ViewportPanel(new ViewportPanelOptions(
                        _play.Session, Selection, () => _surface, () => { }, () => { }, new CorePanelTestHarness.StubFeed()));
                    break;
                case "timeline":
                    var clips = new TimelineAndVfxPanelTests.FakeAssetCatalogue();
                    clips.Add(TimelinePanel.ClipKind, ClipPath);
                    _panel = new TimelinePanel(new TimelineOptions(
                        _main, clips, _play.Session, () => Selection.Current, () => _surface, _services.Toast, () => { }, () => { }));
                    break;
                default:
                    _panel = new InspectorPanel(new InspectorPanelOptions(
                        _main, new AssetCatalogue(_main), () => _play.Session.Shown, () => Selection.Current, () => null,
                        new EditorFields(new FieldsOptions(() => { }, () => _surface)), menus, () => _surface, () => { }, () => _now));
                    break;
            }
            _panel.Register(registry);
            _registry = registry;
        }

        public static async Task<Rig> StartAsync(string owner)
        {
            var rig = new Rig(owner);
            foreach (var (app, _) in rig._apps.Values)
            {
                await app.StartAsync();
                app.World.Spawn(CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init());
            }
            await rig._main.CallAsync("world.apply", new JsonObject
            {
                ["ops"] = new JsonArray(new JsonObject
                {
                    ["op"] = "insert",
                    ["entity"] = "hero",
                    ["components"] = new JsonObject
                    {
                        ["icicle.AnimationPlayer"] = new JsonObject { ["clip"] = new JsonArray($"{TimelinePanel.ClipKind}:{ClipPath}", "", "", "") },
                    },
                }),
            });
            (rig._tree, rig._surface) = CorePanelTestHarness.CreateMemoizedSurface(rig._panel, owner);
            if (owner == "gizmo") Assert.True((await rig._registry.RunAsync("tool.move")).Ok);
            await rig._main.CurrentAsync();
            rig.Selection.Set(["hero"], "hero");
            await rig.UntilAsync(() => rig.Handle() is not null);
            await rig.SettleAsync();
            return rig;
        }

        // Where a press takes hold of what this owner drags.
        private (double X, double Y)? Handle()
        {
            if (_owner == "gizmo")
            {
                // The camera looks at the hero, so its Move gizmo is in the middle and the X arrow to the right.
                return Calls.Contains(("main", "render.bounds")) && _tree!.FindKey("viewport-picture-0") is { } pic
                    ? (pic.X + pic.Width / 2.0 + 48.0, pic.Y + pic.Height / 2.0)
                    : null;
            }
            return _tree!.FindKey(_owner == "timeline" ? "key-1" : "icicle.Transform/translation.0") is { Width: > 0.0 } at
                ? (at.X + at.Width / 2.0, at.Y + at.Height / 2.0)
                : null;
        }

        private ProtocolSend Connect(string id) => async (raw, ct) =>
        {
            var request = JsonNode.Parse(raw)!.AsObject();
            var method = request["method"]!.GetValue<string>();
            Calls.Add((id, method));
            if (method == "render.debug_draw" && request["params"]!["layer"]!.GetValue<string>().StartsWith("editor.gizmo:", StringComparison.Ordinal))
                GizmoShown = request["params"]!["shapes"]!.AsArray().Count > 0;
            if (Hold is { } hold && hold.Method == method) await hold.Until;
            JsonObject Answer(string key, JsonNode value) => new()
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request["id"]?.DeepClone(),
                [key] = value,
            };
            if (Refused == method)
                return Answer("error", new JsonObject { ["code"] = -32000, ["message"] = "Refused by the App." }).ToJsonString();
            if (method == "render.view_info")
            {
                return Answer("result", new JsonObject
                {
                    ["views"] = new JsonArray(new JsonObject
                    {
                        ["window"] = "main",
                        ["path"] = "icicle.forwardPlus",
                        ["transform"] = new JsonArray([.. TransformMath.GlobalMatrix(new TransformData(
                            new Vector3(0, 0, 10), new Vector4(0, 0, 0, 1), Vector3.One)).Select(static v => (JsonNode)v)]),
                        ["projection"] = new JsonArray(1, 0, 0, 0, 0, 1.732, 0, 0, 0, 0, 0.0002, -1, 0, 0, 0.1, 0),
                    }),
                }).ToJsonString();
            }
            if (method == "asset.read") return Answer("result", new JsonObject { ["json"] = Clip() }).ToJsonString();
            if (method.StartsWith("render.", StringComparison.Ordinal) || method.StartsWith("host.", StringComparison.Ordinal))
                return Answer("result", new JsonObject()).ToJsonString();
            return await _apps[id].Send(raw, ct);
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
            _now += 100.0;
            foreach (var (app, _) in _apps.Values) app.Step(0.016);
            _pump.RunScoped(() => _panel.Frame(new PanelFrame(0.016, _now, Visible: true)));
            _pump.Drain();
            CorePanelTestHarness.BuildTwoFrames(_tree!);
            await Task.Delay(2);
        }

        public void Press(InputModifier modifiers = InputModifier.None)
        {
            _at = Handle()!.Value;
            Send(PointerPhase.Down, modifiers);
        }

        public void Drag(double dx)
        {
            for (var i = 0; i < 4; i++)
            {
                _at.X += dx / 4.0;
                Send(PointerPhase.Move, dx: dx / 4.0);
            }
        }

        public void Release() => Send(PointerPhase.Up);

        /// <summary>What Esc does while the pointer holds something.</summary>
        public void Escape() => _pump.RunScoped(() =>
        {
            _surface!.CancelGesture();
            EditorAsync.Track(_panel.CancelGesturesAsync(), "test.cancel");
        });

        private void Send(PointerPhase phase, InputModifier modifiers = InputModifier.None, double? dx = null) =>
            _pump.RunScoped(() => _surface!.Dispatch(new PointerInputEvent(
                "main", phase, 1, _at.X, _at.Y, phase == PointerPhase.Move ? -1 : 0, phase == PointerPhase.Up ? 0 : 1, modifiers, dx, 0.0)));

        public async Task PlayAsync()
        {
            await _play.ToggleAsync(_now);
            await SettleAsync();
        }

        public async Task UndoAsync() => Assert.NotNull(await _main.Undo.UndoAsync());

        /// <summary>The X of every Entity that is off the origin, or how far the dragged key is from where it began.</summary>
        public double[] Moved(string id = "main")
        {
            if (_owner == "timeline")
            {
                var time = Clip()["channels"]![0]!["times"]![1]!.GetValue<double>();
                return time == 0.5 ? [] : [time - 0.5];
            }
            var world = _apps[id].App.World;
            return [.. world.Roots()
                .Select(e => world.TryGet(e, CoreComponents.Transform, out var at) ? (double)at.Translation.X : 0.0)
                .Where(static x => x != 0.0)];
        }

        private JsonNode Clip()
        {
            Assert.True(_files.TryGetText(ClipPath, out var text));
            return TomlParser.Parse(text);
        }

        public int EntityCount => _apps["main"].App.World.Roots().Count;

        public async ValueTask DisposeAsync()
        {
            foreach (var (app, _) in _apps.Values) await app.DisposeAsync();
        }
    }
    [Theory]
    [InlineData("gizmo")]
    [InlineData("timeline")]
    [InlineData("field")]
    public async Task ADragIsOneUndoGroupFromPressToRelease(string owner)
    {
        await using var rig = await Rig.StartAsync(owner);

        rig.Press();
        var before = rig.LiveWrites;
        rig.Drag(40.0);
        await rig.SettleAsync();
        var first = rig.LiveWrites;
        Assert.True(first > before, "The first move does not show while the pointer is down.");
        rig.Drag(40.0);
        await rig.SettleAsync();
        Assert.True(rig.LiveWrites > first, "A later move does not show while the pointer is down.");
        rig.Release();
        await rig.UntilAsync(() => rig.Undo.CanUndo);

        Assert.True(Assert.Single(rig.Moved()) > 0.0);
        Assert.Equal(1, rig.Undo.Depth);
        await rig.UndoAsync();
        Assert.Empty(rig.Moved());
        Assert.False(rig.Undo.CanUndo);
        Assert.Empty(rig.Toasts);
    }

    [Theory]
    [InlineData("gizmo")]
    [InlineData("timeline")]
    [InlineData("field")]
    public async Task EscapeDuringADragPutsBackWhatItChanged(string owner)
    {
        await using var rig = await Rig.StartAsync(owner);

        rig.Press();
        rig.Drag(40.0);
        await rig.SettleAsync();
        rig.Escape();
        rig.Drag(40.0);
        rig.Release();
        await rig.SettleAsync();

        Assert.Empty(rig.Moved());
        Assert.False(rig.Undo.CanUndo);
        Assert.Empty(rig.Toasts);
    }

    [Theory]
    [InlineData("gizmo")]
    [InlineData("timeline")]
    [InlineData("field")]
    public async Task ADragTheAppRefusesTellsTheReasonOnce(string owner)
    {
        await using var rig = await Rig.StartAsync(owner);
        rig.Refused = rig.FinalMethod;

        rig.Press();
        rig.Drag(40.0);
        await rig.SettleAsync();
        rig.Drag(40.0);
        rig.Release();
        await rig.UntilAsync(() => rig.Toasts.Count > 0);
        await rig.SettleAsync();

        Assert.Equal("Refused by the App.", Assert.Single(rig.Toasts).Detail);
        Assert.Empty(rig.Moved());
        Assert.False(rig.Undo.CanUndo);
    }

    [Theory]
    [InlineData("gizmo")]
    [InlineData("timeline")]
    [InlineData("field")]
    public async Task ADragKeepsWritingTheAppItBeganIn(string owner)
    {
        await using var rig = await Rig.StartAsync(owner);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hold = (rig.LiveMethod, held.Task);

        // The second half of the drag waits behind the first when Play starts and the Panel shows the Play App.
        rig.Press();
        rig.Drag(40.0);
        rig.Drag(40.0);
        await rig.PlayAsync();
        held.SetResult();
        rig.Release();
        await rig.UntilAsync(() => rig.Undo.CanUndo);

        Assert.Single(rig.Moved());
        Assert.DoesNotContain(("play", rig.LiveMethod), rig.Calls);
        Assert.Empty(rig.Toasts);
    }

    [Fact]
    public async Task ShiftDraggingTheGizmoMovesACopyInTheSameUndoGroup()
    {
        await using var rig = await Rig.StartAsync("gizmo");

        rig.Press(InputModifier.Shift);
        rig.Drag(80.0);
        rig.Release();
        await rig.UntilAsync(() => rig.Undo.CanUndo);

        Assert.Equal(2, rig.EntityCount);
        Assert.Single(rig.Moved());
        Assert.NotEqual("hero", Assert.Single(rig.Selection.Current.Ids));
        Assert.Equal(1, rig.Undo.Depth);
        await rig.UndoAsync();
        Assert.Equal(1, rig.EntityCount);
        Assert.Equal("hero", Assert.Single(rig.Selection.Current.Ids));
    }

    [Fact]
    public async Task ReleasingTheGizmoWhileItsCopyIsBeingMadeLetsGoOfIt()
    {
        await using var rig = await Rig.StartAsync("gizmo");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hold = ("world.duplicate", held.Task);

        rig.Press(InputModifier.Shift);
        await rig.UntilAsync(() => rig.Calls.Contains(("main", "world.duplicate")));
        rig.Release();
        held.SetResult();
        await rig.UntilAsync(() => rig.Undo.CanUndo);
        await rig.SettleAsync();

        // Nothing is held any more: the gizmo follows the selection, and the next drag starts afresh.
        var copy = rig.Selection.Current;
        rig.Selection.Clear();
        await rig.SettleAsync();
        Assert.False(rig.GizmoShown);
        rig.Selection.Set(copy);
        await rig.SettleAsync();
        Assert.True(rig.GizmoShown);
        Assert.Empty(rig.Moved());
        Assert.Equal(2, rig.EntityCount);
        Assert.Equal(1, rig.Undo.Depth);
        rig.Press();
        rig.Drag(40.0);
        rig.Release();
        await rig.UntilAsync(() => rig.Undo.Depth == 2);
        Assert.Single(rig.Moved());
    }

    [Fact]
    public async Task EscapeWhileTheCopyIsBeingMadeLeavesNoCopy()
    {
        await using var rig = await Rig.StartAsync("gizmo");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hold = ("world.duplicate", held.Task);

        rig.Press(InputModifier.Shift);
        await rig.UntilAsync(() => rig.Calls.Contains(("main", "world.duplicate")));
        rig.Escape();
        held.SetResult();
        await rig.SettleAsync();
        rig.Drag(40.0);
        rig.Release();
        await rig.SettleAsync();

        Assert.Equal(1, rig.EntityCount);
        Assert.Empty(rig.Moved());
        Assert.Equal("hero", Assert.Single(rig.Selection.Current.Ids));
        Assert.False(rig.Undo.CanUndo);
        rig.Selection.Clear();
        await rig.SettleAsync();
        Assert.False(rig.GizmoShown);
    }

    [Fact]
    public async Task ACopyTheAppRefusesToMakeCancelsTheDrag()
    {
        await using var rig = await Rig.StartAsync("gizmo");
        rig.Refused = "world.duplicate";

        rig.Press(InputModifier.Shift);
        rig.Drag(40.0);
        await rig.SettleAsync();
        rig.Drag(40.0);
        rig.Release();
        await rig.SettleAsync();

        Assert.Equal("Refused by the App.", Assert.Single(rig.Toasts).Detail);
        Assert.Empty(rig.Moved());
        Assert.False(rig.Undo.CanUndo);
    }
}
