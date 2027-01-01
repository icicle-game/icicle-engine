using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Dock;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.Viewport;
using Icicle.Nature;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>What the pointer does in the picture of the Viewport, on a real App whose World holds a Scene Instance.</summary>
public sealed class ViewportPointerTests
{
    private const string Hut = "assets/hut.scene";

    private sealed class Rig : IAsyncDisposable
    {
        private readonly Dictionary<string, ulong[]> _outlined = new(StringComparer.Ordinal);
        private readonly double _scale;

        public RealAppRig Apps { get; }
        public ViewportPanel Panel { get; }
        public CorePanelTestHarness.MemoryPreferences Preferences { get; } = new();
        public List<(string Method, JsonObject Given)> Picks { get; } = [];
        public List<ulong[]> Framed { get; } = [];

        /// <summary>What is drawn wherever a pick looks.</summary>
        public ulong? Under { get; set; }

        private Rig(double scale)
        {
            _scale = scale;
            Apps = new RealAppRig(new Dictionary<string, string>
            {
                [Hut] = """
                    format = "icicle.scene@1"

                    [components]
                    "icicle.Transform" = 1

                    [[entities]]
                    id = "door"
                    [entities.components."icicle.Transform"]

                    [[entities]]
                    id = "roof"
                    [entities.components."icicle.Transform"]
                    """,
            });
            Apps.Faked["render.pick"] = given => Pick("render.pick", given, Hit());
            Apps.Faked["render.pick_rect"] = given => Pick("render.pick_rect", given, new JsonObject { ["entities"] = Under is null ? new JsonArray() : new JsonArray(Hit()) });
            Apps.Faked["render.set_highlight"] = Outline;
            Apps.Faked["render.bounds"] = Box;
            Panel = new ViewportPanel(new ViewportPanelOptions(
                Apps.Play, Apps.Selection, () => Apps.Surface, () => { }, () => { }, new CorePanelTestHarness.StubFeed(), Preferences: Preferences));
            new EntityCommands(new EntityCommandOptions(
                () => Apps.Main, () => Apps.Surface, Apps.Menus, () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))))).Register(Apps.Registry);
        }

        public static async Task<Rig> StartAsync(double scale = 1.0, Action<World>? more = null)
        {
            var rig = new Rig(scale);
            await rig.Apps.StartAsync(world =>
            {
                world.Spawn(CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init());
                more?.Invoke(world);
            });
            await rig.Apps.SpawnAsync("hut", new JsonObject
            {
                ["icicle.Transform"] = new JsonObject(),
                ["icicle.SceneInstance"] = new JsonObject { ["scene"] = $"icicle.scene:{Hut}" },
            });
            rig.Apps.Show((PanelIds.Viewport, rig.Panel));
            rig.Apps.Tree.SystemScale = scale;
            await rig.Apps.UntilAsync(() => rig.Apps.Main.LastIndex is { } index && index.EntityOf("hut") is { } hut && index.Derived(hut).Length == 2 &&
                rig.Panel.State().Viewports[0].Camera is not null);
            return rig;
        }

        public ulong Entity(string id) => Apps.Main.LastIndex!.EntityOf(id)!.Value;
        public ulong[] Parts => [.. Apps.Main.LastIndex!.Derived(Entity("hut"))];
        public string IdOf(ulong entity) => Apps.Main.LastIndex!.IdOf(entity);
        public ulong[] Outlined(string layer) => _outlined.GetValueOrDefault(layer, []);
        public string Selected => string.Join(' ', Apps.Selection.Current.Ids);

        private JsonObject Hit() => Under is { } entity
            ? new JsonObject { ["entity"] = entity, ["sceneId"] = Apps.Main.LastIndex!.SceneIdOf(entity), ["point"] = new JsonArray(1.0, 2.0, 3.0) }
            : new JsonObject { ["entity"] = null };

        private JsonObject Pick(string method, JsonObject given, JsonObject answer)
        {
            Picks.Add((method, given));
            return answer;
        }

        private JsonObject Outline(JsonObject given)
        {
            _outlined[given["layer"]!.GetValue<string>()] = Entities(given);
            return new JsonObject();
        }

        private JsonObject Box(JsonObject given)
        {
            Framed.Add(Entities(given));
            return new JsonObject { ["min"] = new JsonArray(-1, -1, -1), ["max"] = new JsonArray(1, 1, 1) };
        }

        private static ulong[] Entities(JsonObject given) => [.. given["entities"]!.AsArray().Select(static e => e!.GetValue<ulong>())];

        /// <summary>A window point inside a pixel of the picture; Wayland and browsers report the pointer between pixels too.</summary>
        public (double X, double Y) At(int x, int y, double within = 0.3)
        {
            var picture = Apps.Tree.FindKey("viewport-picture-0")!;
            return ((Math.Round(picture.X * _scale) + x + within) / _scale, (Math.Round(picture.Y * _scale) + y + within) / _scale);
        }

        public void Send(PointerPhase phase, int x, int y, int button = 0)
        {
            var at = At(x, y);
            Apps.Dispatch(new PointerInputEvent(
                "main", phase, 1, at.X, at.Y, phase == PointerPhase.Move ? -1 : button, phase == PointerPhase.Up ? 0 : 1 << button));
        }

        public async Task ClickAsync(ulong? on, int times = 1)
        {
            Under = on;
            // Far enough apart in time that two calls are not one double-click.
            await Apps.SettleAsync();
            for (var i = 0; i < times; i++)
            {
                Send(PointerPhase.Down, 440, 330);
                Send(PointerPhase.Up, 440, 330);
            }
            await Apps.SettleAsync();
        }

        public ValueTask DisposeAsync() => Apps.DisposeAsync();
    }

    [Fact]
    public async Task AnAnswerThatComesAfterThePointerLeftOutlinesNothing()
    {
        await using var rig = await Rig.StartAsync();
        rig.Under = rig.Entity("hero");
        var picked = new TaskCompletionSource();
        rig.Apps.Hold = ("render.pick", picked.Task);
        rig.Send(PointerPhase.Move, 440, 330);
        await rig.Apps.UntilAsync(() => rig.Picks.Count == 1);
        // Out of the picture, above it.
        rig.Send(PointerPhase.Move, 440, -20);
        await rig.Apps.SettleAsync();
        rig.Apps.Hold = null;
        picked.SetResult();
        await rig.Apps.UntilAsync(() => rig.Apps.Late.Count == 1);
        await rig.Apps.SettleAsync();
        Assert.Empty(rig.Outlined("hover"));

        // Hovered again it has its outline.
        await rig.Apps.UntilAsync(() =>
        {
            rig.Send(PointerPhase.Move, 440, 331);
            return rig.Outlined("hover").SequenceEqual([rig.Entity("hero")]);
        });
    }

    /// <summary>Every blade of grass in front of it would get an outline.</summary>
    [Fact]
    public async Task GroundIsPickedAndFramedButNotOutlined()
    {
        Entity tile = default;
        await using var rig = await Rig.StartAsync(more: world =>
        {
            var ground = world.Spawn(CoreComponents.SceneId.Init("ground"), CoreComponents.Transform.Init());
            tile = world.Spawn(new Generated(), new ChildOf(ground), new Transform(), new TerrainTile());
        });
        rig.Under = tile.Raw;
        rig.Send(PointerPhase.Move, 440, 330);
        await rig.Apps.SettleAsync();
        Assert.Equal([rig.Entity("ground")], rig.Outlined("hover"));
        await rig.ClickAsync(tile.Raw);
        Assert.Equal("ground", rig.Selected);
        Assert.Equal([rig.Entity("ground")], rig.Outlined("selection"));
        Assert.Equal([rig.Entity("ground")], rig.Outlined("active"));
        await rig.Apps.RunAsync("viewport.frame-selection");
        Assert.Contains(tile.Raw, rig.Framed.Last());
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public async Task AClickPicksThePixelUnderThePointer(double scale)
    {
        await using var rig = await Rig.StartAsync(scale);
        rig.Under = rig.Entity("hero");

        rig.Send(PointerPhase.Down, 437, 322);
        rig.Send(PointerPhase.Up, 437, 322);
        await rig.Apps.SettleAsync();

        Assert.Equal("""{"window":"main","x":437,"y":322}""", Assert.Single(rig.Picks).Given.ToJsonString());
        Assert.Equal("hero", rig.Selected);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    public async Task ABoxPicksThePixelsInItAndStopsAtTheEdgeOfThePicture(double scale)
    {
        await using var rig = await Rig.StartAsync(scale);
        rig.Under = rig.Entity("hero");

        async Task<string> BoxAsync((int X, int Y) from, (int X, int Y) to)
        {
            rig.Apps.Selection.Clear();
            rig.Send(PointerPhase.Down, from.X, from.Y);
            rig.Send(PointerPhase.Move, to.X, to.Y);
            rig.Send(PointerPhase.Up, to.X, to.Y);
            await rig.Apps.SettleAsync();
            Assert.Equal("hero", rig.Selected);
            return rig.Picks.Last(static p => p.Method == "render.pick_rect").Given.ToJsonString();
        }

        Assert.Equal("""{"window":"main","x":411,"y":313,"width":42,"height":27}""", await BoxAsync((453, 340), (411, 313)));
        Assert.Equal("""{"window":"main","x":0,"y":0,"width":453,"height":340}""", await BoxAsync((453, 340), (-9, -5)));
    }

    [Fact]
    public async Task ADropLandsOnWhatIsUnderThePointer()
    {
        await using var rig = await Rig.StartAsync(1.25);
        rig.Under = rig.Entity("hero");

        var at = rig.At(437, 322);
        Assert.Equal((1.0, 2.0, 3.0), await rig.Panel.DropPointAsync(0, at.X, at.Y));
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public async Task APointerOnAWholePixelIsOnThatPixel(double scale)
    {
        await using var rig = await Rig.StartAsync(scale);
        rig.Under = rig.Entity("hero");

        for (var i = 0; i < 300; i++)
        {
            var at = rig.At(i, i, within: 0.0);
            await rig.Panel.DropPointAsync(0, at.X, at.Y);
        }

        Assert.Equal(
            Enumerable.Range(0, 300).Select(static i => (i, i)),
            rig.Picks.Select(static p => (p.Given["x"]!.GetValue<int>(), p.Given["y"]!.GetValue<int>())));
    }

    [Fact]
    public async Task AFlySpeedSetDuringPlayStaysAfterIt()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Apps.PlayAsync();
        await rig.Apps.RunAsync("viewport.camera-speed", new JsonObject { ["speed"] = 7.0 });
        await rig.Apps.PlayAsync();
        Assert.Equal(7.0, rig.Panel.State().Viewports[0].Camera!.Speed);
    }

    [Fact]
    public async Task AFlySpeedSetInAPresetViewStaysInThePerspectiveOne()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Apps.RunAsync("viewport.view", new JsonObject { ["view"] = "top" });
        await rig.Apps.RunAsync("viewport.camera-speed", new JsonObject { ["speed"] = 7.0 });
        await rig.Apps.RunAsync("viewport.view", new JsonObject { ["view"] = "perspective" });
        Assert.Equal(7.0, rig.Panel.State().Viewports[0].Camera!.Speed);
    }

    [Fact]
    public async Task TheFlySpeedTheWheelSetIsRemembered()
    {
        await using var rig = await Rig.StartAsync();
        double Speed(int cell) => rig.Panel.State().Viewports[cell].Camera!.Speed;
        Assert.True((await rig.Apps.Registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 4 })).Ok);
        await rig.Apps.SettleAsync();
        var before = Speed(0);

        rig.Send(PointerPhase.Down, 440, 330, button: 2);
        var at = rig.At(440, 330);
        for (var i = 0; i < 3; i++) rig.Apps.Dispatch(new WheelInputEvent("main", at.X, at.Y, 0, 1));
        Assert.Empty(rig.Preferences.Written);
        rig.Send(PointerPhase.Up, 440, 330, button: 2);
        await rig.Apps.SettleAsync();

        var saved = Assert.Single(rig.Preferences.Written);
        Assert.Equal(("viewport", "cameraSpeed"), (saved.Key.Table, saved.Key.Key));
        Assert.True(saved.Value!.GetValue<double>() > before);
        Assert.All([0, 1, 2, 3], cell => Assert.Equal(saved.Value!.GetValue<double>(), Speed(cell)));

        rig.Preferences.Written.Clear();
        rig.Send(PointerPhase.Down, 440, 330, button: 2);
        rig.Send(PointerPhase.Up, 440, 330, button: 2);
        await rig.Apps.SettleAsync();
        Assert.Empty(rig.Preferences.Written);
    }

    [Fact]
    public async Task ADoubleClickEntersASceneInstanceUntilTheSelectionLeavesIt()
    {
        await using var rig = await Rig.StartAsync();
        var (door, roof) = (rig.Parts[0], rig.Parts[1]);

        await rig.ClickAsync(door);
        Assert.Equal("hut", rig.Selected);
        await rig.ClickAsync(door, times: 2);
        Assert.Equal(rig.IdOf(door), rig.Selected);
        await rig.ClickAsync(roof);
        Assert.Equal(rig.IdOf(roof), rig.Selected);

        await rig.ClickAsync(rig.Entity("hero"));
        Assert.Equal("hero", rig.Selected);
        await rig.ClickAsync(roof);
        Assert.Equal("hut", rig.Selected);
    }

    [Fact]
    public async Task ThePointerOutlinesWhatAClickWouldSelect()
    {
        await using var rig = await Rig.StartAsync();
        var (door, roof) = (rig.Parts[0], rig.Parts[1]);
        async Task<ulong[]> HoverAsync(ulong? over, int x)
        {
            rig.Under = over;
            await Task.Delay(120);
            rig.Send(PointerPhase.Move, x, 330);
            await rig.Apps.SettleAsync();
            return rig.Outlined("hover");
        }

        Assert.Equal([rig.Entity("hut"), door, roof], await HoverAsync(door, 441));
        Assert.Equal([rig.Entity("hero")], await HoverAsync(rig.Entity("hero"), 442));
        await rig.ClickAsync(door, times: 2);
        Assert.Equal([roof], await HoverAsync(roof, 443));
        Assert.Empty(await HoverAsync(null, 444));
    }

    [Fact]
    public async Task ASelectedSceneInstanceIsOutlinedAndFramedByItsParts()
    {
        await using var rig = await Rig.StartAsync();
        ulong[] hut = [rig.Entity("hut"), .. rig.Parts];

        rig.Apps.Selection.Set(["hut"], "hut");
        await rig.Apps.SettleAsync();
        Assert.Equal(hut, rig.Outlined("selection"));
        Assert.Equal(hut, rig.Outlined("active"));

        rig.Framed.Clear();
        Assert.True((await rig.Apps.Registry.RunAsync("viewport.frame-selection")).Ok);
        Assert.Equal(hut, Assert.Single(rig.Framed));
    }

    [Fact]
    public async Task DeletingAPartOfASceneInstanceTellsWhyItStays()
    {
        await using var rig = await Rig.StartAsync();
        var door = rig.IdOf(rig.Parts[0]);

        rig.Apps.Selection.Set(["hero", door], door);
        Assert.True((await rig.Apps.Registry.RunAsync("entity.delete")).Ok);
        await rig.Apps.SettleAsync();

        Assert.Null(rig.Apps.Main.LastIndex!.EntityOf("hero"));
        Assert.Equal(2, rig.Parts.Length);
        Assert.Equal(door, rig.Selected);
        Assert.Contains("scene instance", Assert.Single(rig.Apps.Services.Statuses), StringComparison.Ordinal);
    }
}
