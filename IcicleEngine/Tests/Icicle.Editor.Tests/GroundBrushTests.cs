using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.Inspector;
using Icicle.Editor.Viewport;
using Icicle.Nature;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>Ground is shaped and planted with a brush in the picture of the Viewport, and its plants are listed in the Inspector.</summary>
public sealed class GroundBrushTests
{
    private const string Hills = "Assets/Hills.terrain";
    private const string Meadow = "Assets/Hills.plants";

    private sealed class Rig : IAsyncDisposable
    {
        public RealAppRig Apps { get; }
        public ViewportPanel Panel { get; }

        private Rig(int size)
        {
            Apps = new RealAppRig(new Dictionary<string, string>
            {
                [Hills] = TomlEmitter.Emit(new TerrainField(size).ToJson()),
                [Meadow] = TomlEmitter.Emit(new PlantField(64, [new() { Name = "Grass" }, new() { Name = "Poppies", Shape = PlantShape.Flower }]).ToJson()),
            });
            var files = new GroundFiles(Apps.Assets, Apps.Services.Toast, () => { Panel!.Invalidate(); Inspector!.Invalidate(); });
            Panel = new ViewportPanel(new ViewportPanelOptions(
                Apps.Play, Apps.Selection, () => Apps.Surface, () => { }, () => { }, new CorePanelTestHarness.StubFeed(), Ground: files, Assets: Apps.Assets));
            Inspector = new InspectorPanel(new InspectorPanelOptions(
                Apps.Main, Apps.Assets, () => Apps.Main, () => Apps.Selection.Current, static () => null,
                new EditorFields(new FieldsOptions(() => Inspector!.Invalidate(), () => Apps.Surface)), Apps.Menus, () => Apps.Surface, () => { }, () => Apps.Now, Ground: files));
        }

        public InspectorPanel Inspector { get; }

        /// <summary>A Terrain and a lamp, seen from 40 m above the middle of the ground.</summary>
        public static async Task<Rig> StartAsync(bool inspect = false, int size = 64)
        {
            var rig = new Rig(size);
            await rig.Apps.StartAsync();
            await rig.Apps.SpawnAsync("lamp", new JsonObject { ["icicle.Transform"] = new JsonObject() });
            await rig.Apps.SpawnAsync("ground", new JsonObject
            {
                ["icicle.Transform"] = new JsonObject(),
                ["icicle.Terrain"] = new JsonObject { ["heights"] = $"icicle.terrain:{Hills}" },
                ["icicle.Plants"] = new JsonObject { ["paint"] = $"icicle.plants:{Meadow}" },
            });
            rig.Apps.Show(inspect ? [(PanelIds.Viewport, rig.Panel), (PanelIds.Inspector, rig.Inspector)] : [(PanelIds.Viewport, rig.Panel)]);
            await rig.Apps.UntilAsync(() => rig.Panel.State().Viewports[0].Camera is not null);
            await rig.Apps.RunAsync("viewport.set-camera", new JsonObject { ["translation"] = new JsonArray(0, 40, 0), ["rotation"] = new JsonArray(-0.7071068, 0, 0, 0.7071068) });
            await rig.Apps.SettleAsync();
            return rig;
        }

        public async Task SelectAsync(string id)
        {
            Apps.Selection.Set([id], id);
            await Apps.UntilAsync(() => (Apps.Tree.FindKey("brush-bar") is not null) == (id == "ground"));
        }

        public TerrainField OnDisk => TerrainField.Parse(TomlParser.Parse(Apps.Text(Hills)));
        public PlantField PaintOnDisk => PlantField.Parse(TomlParser.Parse(Apps.Text(Meadow)));

        /// <summary>The pointer in the middle of the picture, or beside it by a share of its height.</summary>
        public void Pointer(PointerPhase phase, double aside = 0.0, InputModifier modifiers = InputModifier.None)
        {
            var picture = Apps.Tree.FindKey("viewport-picture-0")!.Rect;
            Apps.Dispatch(new PointerInputEvent("main", phase, 1, picture.X + picture.Width / 2 + aside * picture.Height, picture.Y + picture.Height / 2,
                phase == PointerPhase.Move ? -1 : 0, phase == PointerPhase.Up ? 0 : 1, Modifiers: modifiers));
        }

        public async Task StrokeAsync(InputModifier modifiers = InputModifier.None, int frames = 10)
        {
            Pointer(PointerPhase.Down, modifiers: modifiers);
            for (var i = 0; i < frames; i++) await Apps.FrameAsync();
            Pointer(PointerPhase.Up, modifiers: modifiers);
            await Apps.SettleAsync();
        }

        public ValueTask DisposeAsync() => Apps.DisposeAsync();
    }

    [Fact]
    public async Task ADragRaisesTheGroundWithEachFrameAndIsOneStepOfUndo()
    {
        await using var rig = await Rig.StartAsync();
        await rig.SelectAsync("ground");
        rig.Apps.Click("tool-raise");
        await rig.Apps.SettleAsync();

        rig.Pointer(PointerPhase.Down);
        await rig.Apps.FrameAsync();
        await rig.Apps.FrameAsync();
        rig.Pointer(PointerPhase.Move, aside: -0.2);
        for (var i = 0; i < 8; i++) await rig.Apps.FrameAsync();
        // The App has seen it grow, while the file is as it was; it is sent what changed and not the whole ground.
        Assert.Equal(0f, rig.OnDisk[0, 0]);
        Assert.True(rig.Apps.Sent("asset.preview").Count > 2);
        Assert.All(rig.Apps.Sent("asset.preview"), static sent => Assert.NotNull(sent["patch"]));

        rig.Pointer(PointerPhase.Up, aside: -0.2);
        await rig.Apps.SettleAsync();
        var raised = rig.OnDisk;
        Assert.True(raised[0, 0] > 0.1f && raised[4, 0] > 0.1f && raised[8, 0] > 0.1f, $"{raised[0, 0]}, {raised[4, 0]}, {raised[8, 0]}");
        Assert.Equal(0f, raised[-9, 0]);

        await rig.Apps.DoAsync(() => rig.Apps.Undo.UndoAsync());
        Assert.True(rig.OnDisk.SameIn(new TerrainField(64), -32, -32, 64, 64));
        Assert.False(rig.Apps.Undo.CanUndo);
        Assert.Empty(rig.Apps.Toasts);
    }

    [Fact]
    public async Task ShiftTurnsAToolRoundAndEscapeTakesAStrokeBack()
    {
        await using var rig = await Rig.StartAsync();
        await rig.SelectAsync("ground");
        await rig.Apps.RunAsync("tool.raise");
        await rig.StrokeAsync(InputModifier.Shift);
        Assert.True(rig.OnDisk[0, 0] < -0.1f, $"{rig.OnDisk[0, 0]}");
        var before = rig.Apps.Text(Hills);

        rig.Pointer(PointerPhase.Down);
        for (var i = 0; i < 5; i++) await rig.Apps.FrameAsync();
        await rig.Apps.DoAsync(() => rig.Panel.CancelGesturesAsync());
        rig.Pointer(PointerPhase.Up);
        await rig.Apps.SettleAsync();
        Assert.Equal(before, rig.Apps.Text(Hills));

        await rig.Apps.RunAsync("tool.level");
        await rig.Apps.RunAsync("viewport.brush-strength", new JsonObject { ["percent"] = 100 });
        rig.Pointer(PointerPhase.Down, aside: 0.45);
        for (var i = 0; i < 5; i++) await rig.Apps.FrameAsync();
        rig.Pointer(PointerPhase.Move);
        for (var i = 0; i < 40; i++) await rig.Apps.FrameAsync();
        rig.Pointer(PointerPhase.Up);
        await rig.Apps.SettleAsync();
        Assert.InRange(rig.OnDisk[0, 0], -0.02f, 0.02f);
    }

    [Fact]
    public async Task TheSameBrushPlantsTheChosenKind()
    {
        await using var rig = await Rig.StartAsync();
        await rig.SelectAsync("ground");
        await rig.Apps.RunAsync("viewport.brush-plant", new JsonObject { ["kind"] = 1 });
        await rig.Apps.RunAsync("viewport.brush-radius", new JsonObject { ["radius"] = 4 });
        await rig.StrokeAsync(frames: 30);
        Assert.Equal((0f, 1f, 0f), (rig.PaintOnDisk.Density(0, 0, 0), rig.PaintOnDisk.Density(1, 0, 0), rig.PaintOnDisk.Density(1, 5, 0)));
        await rig.StrokeAsync(InputModifier.Shift, frames: 30);
        Assert.Equal(0f, rig.PaintOnDisk.Density(1, 0, 0));
        Assert.Equal(0f, rig.OnDisk[0, 0]);
    }

    /// <summary>In one frame a hand goes farther than the brush is wide.</summary>
    [Fact]
    public async Task AFastStrokeHasNoGaps()
    {
        await using var rig = await Rig.StartAsync();
        await rig.SelectAsync("ground");
        await rig.Apps.RunAsync("viewport.brush-plant", new JsonObject { ["kind"] = 0 });
        await rig.Apps.RunAsync("viewport.brush-radius", new JsonObject { ["radius"] = 1 });
        await rig.Apps.RunAsync("viewport.brush-strength", new JsonObject { ["percent"] = 100 });
        rig.Pointer(PointerPhase.Down, aside: -0.1);
        for (var i = 0; i < 24; i++)
        {
            await rig.Apps.FrameAsync();
            await rig.Apps.FrameAsync();
            rig.Pointer(PointerPhase.Move, aside: i % 2 == 0 ? 0.1 : -0.1);
        }
        rig.Pointer(PointerPhase.Up, aside: -0.1);
        await rig.Apps.SettleAsync();
        var paint = rig.PaintOnDisk;
        Assert.Equal(Enumerable.Range(-5, 11), Enumerable.Range(-32, 64).Where(x => paint.Density(0, x, 0) > 0f));
    }

    /// <summary>The paint keeps the size it was made with until somebody paints.</summary>
    [Fact]
    public async Task PlantsGrowOnTheWholeOfAGroundThatWasMadeLarger()
    {
        await using var rig = await Rig.StartAsync(size: 128);
        await rig.SelectAsync("ground");
        await rig.Apps.RunAsync("viewport.set-camera", new JsonObject { ["translation"] = new JsonArray(45, 40, 0), ["rotation"] = new JsonArray(-0.7071068, 0, 0, 0.7071068) });
        await rig.Apps.RunAsync("viewport.brush-plant", new JsonObject { ["kind"] = 0 });
        await rig.StrokeAsync(frames: 30);
        Assert.Equal((128, 1f), (rig.PaintOnDisk.Size, rig.PaintOnDisk.Density(0, 45, 0)));
    }

    [Fact]
    public async Task TheBrushIsThereOnlyForATerrainAndShowsARingOnTheGround()
    {
        await using var rig = await Rig.StartAsync();
        await rig.SelectAsync("lamp");
        Assert.NotNull(rig.Apps.Reason("tool.raise"));
        await rig.SelectAsync("ground");
        await rig.Apps.RunAsync("tool.raise");
        await rig.StrokeAsync();
        var hill = rig.OnDisk;
        Assert.True(hill[0, 0] > 0.1f, $"{hill[0, 0]}");
        await rig.Apps.RunAsync("tool.smooth");
        await rig.Apps.RunAsync("viewport.brush-radius", new JsonObject { ["radius"] = 4 });
        rig.Pointer(PointerPhase.Move);
        await rig.Apps.SettleAsync();
        JsonArray Ring() => rig.Apps.Sent("render.debug_draw").Last(static sent => sent["layer"]!.GetValue<string>() == "editor.brush:main")["shapes"]![0]!["points"]!.AsArray();
        Assert.All(Ring(), at => Assert.Equal(hill.HeightAt(at![0]!.GetValue<float>(), at[2]!.GetValue<float>()) + 0.03f, at[1]!.GetValue<float>(), 0.01f));
        await rig.Apps.RunAsync("viewport.brush-radius", new JsonObject { ["radius"] = 10 });
        await rig.Apps.RunAsync("viewport.brush-larger");
        rig.Pointer(PointerPhase.Move);
        await rig.Apps.SettleAsync();
        Assert.All(Ring(), static at => Assert.Equal(12.0, Math.Sqrt(Math.Pow(at![0]!.GetValue<double>(), 2) + Math.Pow(at[2]!.GetValue<double>(), 2)), 0.1));

        // Another click puts the brush away, and so does another selection.
        rig.Apps.Click("tool-smooth");
        await rig.Apps.SettleAsync();
        Assert.Equal("move", rig.Panel.ActiveTool);
        await rig.Apps.RunAsync("tool.smooth");
        await rig.SelectAsync("lamp");
        await rig.Apps.SettleAsync();
        Assert.Equal("move", rig.Panel.ActiveTool);
        Assert.Empty(rig.Apps.Sent("render.debug_draw").Last(static sent => sent["layer"]!.GetValue<string>() == "editor.brush:main")["shapes"]?.AsArray() ?? []);
    }

    /// <summary>It is left out of the picture then, so nobody would see what the brush does.</summary>
    [Theory]
    [InlineData("""{"rotation":[0,0.3826834,0,0.9238795]}""", """{"rotation":[0,0,0,1]}""")]
    [InlineData("""{"scale":[2,1,1]}""", """{"scale":[1,1,1]}""")]
    public async Task ThereIsNoBrushForATerrainThatIsTurnedOrScaled(string change, string back)
    {
        await using var rig = await Rig.StartAsync();
        await rig.SelectAsync("ground");
        await rig.Apps.RunAsync("tool.raise");
        Task PlaceAsync(string to) => rig.Apps.Main.CallAsync("world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "mutate", ["entity"] = "ground", ["components"] = new JsonObject { ["icicle.Transform"] = JsonNode.Parse(to) } }),
        });
        await PlaceAsync(change);
        await rig.Apps.UntilAsync(() => rig.Apps.Tree.FindKey("brush-bar") is null);
        Assert.NotNull(rig.Apps.Reason("tool.raise"));
        await PlaceAsync(back);
        await rig.Apps.UntilAsync(() => rig.Apps.Tree.FindKey("brush-bar") is not null);
    }

    [Fact]
    public async Task AKindOfPlantsIsChangedInTheInspectorAndKeepsItsPaint()
    {
        await using var rig = await Rig.StartAsync(inspect: true);
        await rig.SelectAsync("ground");
        await rig.Apps.RunAsync("viewport.brush-plant", new JsonObject { ["kind"] = 1 });
        await rig.StrokeAsync(frames: 30);
        await rig.Apps.UntilAsync(() => rig.Apps.Tree.FindKey($"{Meadow}/kinds/1") is not null);
        rig.Apps.Click($"{Meadow}/kinds/1");
        await rig.Apps.SettleAsync();
        void ClickIn(string row, string node) => rig.Apps.Click(rig.Apps.Tree.PaintList.First(n => n.Id.Contains($"/{Meadow}/kinds/1/{row}/", StringComparison.Ordinal) && n.Id.EndsWith($"/{node}", StringComparison.Ordinal)).Id);
        ClickIn("solid", "check");
        await rig.Apps.SettleAsync();
        Assert.NotNull(rig.PaintOnDisk.Kinds[1].Trunk);
        Assert.NotNull(rig.Apps.Tree.FindKey($"{Meadow}/kinds/1/trunk/radius"));

        // Ground as low and high as there can be is no limit, and says so.
        LaidOutUiNode LowestBox() => rig.Apps.Tree.PaintList.First(n => n.Id.Contains($"/{Meadow}/kinds/1/minHeight/", StringComparison.Ordinal) && n.Id.EndsWith("/value", StringComparison.Ordinal));
        string Lowest() => LowestBox().Node.Text!.PlainText;
        Assert.Equal("No limit", Lowest());
        async Task TypeLowestAsync(string text)
        {
            ClickIn("minHeight", "value");
            await rig.Apps.SettleAsync();
            rig.Apps.Key("a", InputModifier.Control);
            if (text.Length > 0) rig.Apps.Type(text);
            else rig.Apps.Key("Backspace");
            rig.Apps.Key("Enter");
            await rig.Apps.SettleAsync();
        }
        await TypeLowestAsync("3");
        Assert.Equal((3f, "3.0 m"), (rig.PaintOnDisk.Kinds[1].MinHeight, Lowest()));
        await TypeLowestAsync("");
        Assert.Equal((-TerrainField.MaxHeight, "No limit"), (rig.PaintOnDisk.Kinds[1].MinHeight, Lowest()));
        // Who drags means a height near 0 and not one near the bottom of the world.
        var box = LowestBox();
        rig.Apps.Pointer(PointerPhase.Down, box.X + 10, box.Y + 5);
        for (var i = 1; i <= 4; i++) rig.Apps.Pointer(PointerPhase.Move, box.X + 10 + i * 10, box.Y + 5, 10);
        rig.Apps.Pointer(PointerPhase.Up, box.X + 50, box.Y + 5);
        await rig.Apps.SettleAsync();
        Assert.InRange(rig.PaintOnDisk.Kinds[1].MinHeight, 0.1f, 20f);

        ClickIn("name", "input");
        await rig.Apps.FrameAsync();
        rig.Apps.Key("a", InputModifier.Control);
        rig.Apps.Type("Daisies");
        rig.Apps.Key("Enter");
        await rig.Apps.SettleAsync();
        Assert.Equal(("Daisies", 1f), (rig.PaintOnDisk.Kinds[1].Name, rig.PaintOnDisk.Density(1, 0, 0)));
    }

    [Fact]
    public async Task TheSizeOfAGroundIsChangedOnItsEntity()
    {
        await using var rig = await Rig.StartAsync(inspect: true);
        await rig.SelectAsync("ground");
        await rig.Apps.UntilAsync(() => rig.Apps.Tree.FindKey($"{Hills}/size") is not null);
        void ClickIn(string node) => rig.Apps.Click(rig.Apps.Tree.PaintList.First(n => n.Id.Contains($"/{Hills}/size/", StringComparison.Ordinal) && n.Id.EndsWith($"/{node}", StringComparison.Ordinal)).Id);
        ClickIn("select");
        await rig.Apps.SettleAsync();
        ClickIn("128");
        await rig.Apps.SettleAsync();
        Assert.Equal(128, rig.OnDisk.Size);
    }

    [Fact]
    public async Task AddingATerrainMakesItsFilesBesideTheSceneAndTakesTheBrush()
    {
        await using var rig = new RealAppRig();
        var taken = 0;
        var commands = new EntityCommands(new EntityCommandOptions(
            () => rig.Main, () => rig.Surface, rig.Menus, () => Task.FromResult(new EntityAddPoint((0, 0), (7, 0, 0))),
            () => GroundFiles.CreateAsync(rig.Assets, "Assets/Scenes", static shape => shape.ToString()), () => taken++))
        {
            Registered = new HashSet<string> { "icicle.Terrain", "icicle.Plants", "icicle.Wind" },
        };
        commands.Register(rig.Registry);
        await rig.StartAsync();
        await rig.RunAsync("entity.create", new JsonObject { ["kind"] = "terrain", ["at"] = new JsonArray(7, 0, 0) });
        await rig.RunAsync("entity.create", new JsonObject { ["kind"] = "terrain" });
        var index = await rig.Main.CurrentAsync();
        Assert.Equal(["icicle.Terrain", "icicle.Terrain", "icicle.Wind"], index.Order.SelectMany(e => index.ComponentsOf(e)).Where(static c => c is "icicle.Terrain" or "icicle.Wind").Order());
        Assert.Equal(["Grass", "Flower", "Bush", "Tree"], PlantField.Parse(TomlParser.Parse(rig.Text("Assets/Scenes/Terrain.plants"))).Kinds.Select(static kind => kind.Name));
        Assert.Equal(2, taken);
        Assert.Contains("baseColorTexture = \"icicle.texture:", rig.Text("Assets/Scenes/Terrain.material"));
        Assert.NotEqual(0, TerrainField.Parse(TomlParser.Parse(rig.Text("Assets/Scenes/Terrain-2.terrain"))).Size);
    }
}
