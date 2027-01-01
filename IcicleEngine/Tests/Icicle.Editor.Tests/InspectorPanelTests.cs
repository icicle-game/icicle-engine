using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Editor.Menus;
using Icicle.Editor.Palette;
using Icicle.Editor.Selection;
using Icicle.Render;
using Icicle.Render.Materials;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Tokens;
using Xunit;

namespace Icicle.Editor.Tests;

public sealed partial class InspectorPanelTests
{
    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    [InlineData((byte)4)]
    public void PngCodecDecodesAllFiveScanlineFilters(byte filter)
    {
        var pixels = new byte[]
        {
            10, 20, 30, 255, 40, 80, 120, 200,
            70, 90, 110, 180, 200, 150, 50, 255,
        };
        var bytes = CorePanelTestHarness.EncodeRgbaPng(2, 2, pixels, filter);

        var decoded = PngCodec.Decode(bytes);
        Assert.Equal(2, decoded.Width);
        Assert.Equal(2, decoded.Height);
        Assert.Equal(pixels, decoded.Pixels);
    }

    [Fact]
    public void InspectorSchemaHumanizesParsesShapesAndMergesMultiValues()
    {
        Assert.Equal("Base Color", InspectorSchema.Humanize("baseColor"));
        Assert.Equal("Hdr Exposure", InspectorSchema.Humanize("hdrExposure"));
        Assert.Equal("Max Steps", InspectorSchema.Humanize("max_steps"));
        Assert.Equal("Mesh Renderer", InspectorSchema.ComponentTitle("icicle.MeshRenderer"));

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["intensity"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                ["enabled"] = new JsonObject { ["type"] = "boolean" },
                ["label"] = new JsonObject { ["type"] = "string" },
                ["mode"] = new JsonObject { ["enum"] = new JsonArray("point", "spot") },
                ["translation"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 3, ["maxItems"] = 3 },
                ["rotation"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 4, ["maxItems"] = 4, ["x-icicle"] = new JsonObject { ["rotation"] = true } },
                ["color"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 4, ["maxItems"] = 4, ["x-icicle"] = new JsonObject { ["color"] = new JsonObject { ["space"] = "linear" } } },
                ["mesh"] = new JsonObject { ["type"] = "string", ["x-icicle"] = new JsonObject { ["asset"] = "icicle.mesh" } },
            },
        };
        var fields = InspectorSchema.FieldsOf(schema);
        Assert.IsType<NumberFieldShape>(fields.First(f => f.Key == "intensity").Shape);
        Assert.IsType<BoolFieldShape>(fields.First(f => f.Key == "enabled").Shape);
        Assert.IsType<StringFieldShape>(fields.First(f => f.Key == "label").Shape);
        Assert.IsType<EnumFieldShape>(fields.First(f => f.Key == "mode").Shape);
        Assert.IsType<VectorFieldShape>(fields.First(f => f.Key == "translation").Shape);
        Assert.IsType<RotationFieldShape>(fields.First(f => f.Key == "rotation").Shape);
        var colorShape = Assert.IsType<ColorFieldShape>(fields.First(f => f.Key == "color").Shape);
        Assert.True(colorShape.Alpha);
        Assert.True(colorShape.Linear);
        Assert.Equal("icicle.mesh", Assert.IsType<AssetFieldShape>(fields.First(f => f.Key == "mesh").Shape).AssetKind);

        // Merge uniform, wholly mixed, and per-element mixed arrays
        var uniform = InspectorSchema.Merge([JsonValue.Create(5), JsonValue.Create(5)]);
        Assert.False(uniform.IsMixed);
        Assert.Equal(5, uniform.Uniform!.GetValue<int>());

        var mixed = InspectorSchema.Merge([JsonValue.Create(1), JsonValue.Create(2)]);
        Assert.True(mixed.IsMixed);

        var partial = InspectorSchema.Merge([new JsonArray(1, 2, 3), new JsonArray(1, 9, 3)]);
        Assert.True(partial.HasElementMix);
        Assert.False(partial.Elements[0].IsMixed);
        Assert.True(partial.Elements[1].IsMixed);
        Assert.False(partial.Elements[2].IsMixed);
    }

    /// <summary>A list too long for one row shows each number in a row of its own, which has to say the unit as well.</summary>
    [Fact]
    public void EachRowOfALongListSaysItsUnit()
    {
        var times = InspectorSchema.FieldsOf(Icicle.Animation.AnimationLayers.Definition.ToJsonSchema()).Single(static f => f.Key == "time");
        var rows = Assert.IsType<GroupFieldShape>(times.Shape).Fields;
        Assert.Equal(12, rows.Length);
        Assert.All(rows, static row => Assert.Equal("s", Assert.IsType<NumberFieldShape>(row.Shape).Spec.Unit));
    }

    [Fact]
    public void MaterialFilesWithShadingModelPreservesCompatibleParamsAndDropsInvalidEnums()
    {
        var target = new ShadingModelInfo("icicle.toon", new JsonObject
        {
            ["properties"] = new JsonObject
            {
                ["params"] = new JsonObject
                {
                    ["properties"] = new JsonObject
                    {
                        ["baseColor"] = new JsonObject { ["type"] = "array" },
                        ["rampMode"] = new JsonObject { ["enum"] = new JsonArray("hard", "soft") },
                    },
                },
            },
        });
        var doc = new JsonObject
        {
            ["shadingModel"] = "icicle.pbr",
            ["params"] = new JsonObject
            {
                ["baseColor"] = new JsonArray(1, 0, 0, 1),
                ["metallic"] = 0.8,
                ["rampMode"] = "invalid-mode",
            },
        };
        var converted = MaterialFiles.WithShadingModel(doc, target);
        Assert.Equal("icicle.toon", converted["shadingModel"]!.GetValue<string>());
        var p = converted["params"]!.AsObject();
        Assert.True(p.ContainsKey("baseColor"));
        Assert.False(p.ContainsKey("metallic"));
        Assert.False(p.ContainsKey("rampMode"));
    }

    [Fact]
    public void InspectorSchemaLocalizesBuiltInComponentsFieldsAndParsesDescriptionsWithCustomFallback()
    {
        // Built-in component and state resource titles localize in zh-CN and en-US.
        Assert.Equal("全局光照", InspectorSchema.ComponentTitle("icicle.GlobalIllumination", MessageCatalog.ZhCn, out var giZhLoc));
        Assert.True(giZhLoc);
        Assert.Equal("Global Illumination", InspectorSchema.ComponentTitle("icicle.GlobalIllumination", MessageCatalog.EnUs, out var giEnLoc));
        Assert.True(giEnLoc);
        Assert.Equal("点光源", InspectorSchema.ComponentTitle("icicle.PointLight", MessageCatalog.ZhCn, out var plZhLoc));
        Assert.True(plZhLoc);

        // Custom game component falls back to humanized title with localized == false.
        Assert.Equal("Custom Comp", InspectorSchema.ComponentTitle("game.CustomComp", MessageCatalog.ZhCn, out var customCompLoc));
        Assert.False(customCompLoc);

        // Description parsing + shared, owner-scoped, and fallback field labels.
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["relocationEnabled"] = new JsonObject { ["type"] = "boolean", ["description"] = "Relocate probes away from geometry." },
                ["debugProbeRadius"] = new JsonObject { ["type"] = "number" },
                ["target"] = new JsonObject { ["type"] = "string" },
                ["myCustomProp"] = new JsonObject { ["type"] = "number", ["description"] = "Custom game property." },
            },
        };
        var fields = InspectorSchema.FieldsOf(schema);
        var reloc = fields.First(f => f.Key == "relocationEnabled");
        var probe = fields.First(f => f.Key == "debugProbeRadius");
        var target = fields.First(f => f.Key == "target");
        var custom = fields.First(f => f.Key == "myCustomProp");

        Assert.Equal("Relocate probes away from geometry.", reloc.Description);
        Assert.Null(probe.Description);
        Assert.Equal("Custom game property.", custom.Description);

        Assert.Equal("探针重定位", InspectorSchema.FieldLabel("icicle.GlobalIllumination", reloc, MessageCatalog.ZhCn, out var relocLoc));
        Assert.True(relocLoc);
        Assert.Equal("Probe Relocation", InspectorSchema.FieldLabel("icicle.GlobalIllumination", reloc, MessageCatalog.EnUs, out _));
        Assert.Equal("调试探针半径", InspectorSchema.FieldLabel("icicle.GlobalIllumination", probe, MessageCatalog.ZhCn, out var probeLoc));
        Assert.True(probeLoc);

        // Owner-scoped override ("icicle.Camera.target") takes precedence over shared ("target").
        Assert.Equal("渲染目标", InspectorSchema.FieldLabel("icicle.Camera", target, MessageCatalog.ZhCn, out var camTargetLoc));
        Assert.True(camTargetLoc);
        Assert.Equal("目标", InspectorSchema.FieldLabel("icicle.NavAgent", target, MessageCatalog.ZhCn, out var navTargetLoc));
        Assert.True(navTargetLoc);

        // Custom field falls back to humanized label with localized == false.
        Assert.Equal("My Custom Prop", InspectorSchema.FieldLabel("game.CustomComp", custom, MessageCatalog.ZhCn, out var customFieldLoc));
        Assert.False(customFieldLoc);
    }

    private sealed class StubPaletteHost(EditorCommandRegistry registry) : IPaletteHost
    {
        public EditorCommandRegistry Registry => registry;
        public ImmutableArray<string> KeysOf(EditorCommand command) => command.Keys;
        public IReadOnlyList<string> Recent() => [];
        public void Run(string commandId) { }
        public void Rebuild() { }
        public void Reveal(int index) { }
        public double? WidthOf(string nodeId) => 360.0;
        public void Focus(string nodeId) { }
        public IReadOnlyList<QuickPickItem<Action>> Prefixed(PalettePrefix prefix) => [];
    }

    private static UiNode? FindNodeByKey(UiNode root, string key)
    {
        if (root.Key == key) return root;
        if (root.Children is null) return null;
        foreach (var child in root.Children)
        {
            var found = FindNodeByKey(child, key);
            if (found is not null) return found;
        }
        return null;
    }

    // Two shared lights, one that a Scene brings, and what a game adds.
    private const string Lamp = "assets/lamp.scene";
    private const string LampText = """
        format = "icicle.scene@1"

        [components]
        "icicle.PointLight" = 1
        "icicle.Transform" = 1

        [[entities]]
        id = "lamp"
        [entities.components."icicle.Transform"]
        [entities.components."icicle.PointLight"]
        intensity = 5.0
        """;

    private static readonly PluginDefinition Game = new("game", register:
    [
        ComponentDefinition.Define("game.CustomComp", ComponentSchema.Create(("myCustomProp", FieldSchema.F32))),
        ComponentDefinition.Define("game.LabelComp", ComponentSchema.Create(("a", FieldSchema.F32), ("speed", FieldSchema.F32))),
        ComponentDefinition.Define("game.LongComp", ComponentSchema.Create(("howFastTheWaterRisesInTheCave", FieldSchema.F32))),
        ComponentDefinition.Define("game.OtherComp", ComponentSchema.Create(("count", FieldSchema.I32))),
        ComponentDefinition.Define("game.Watch", ComponentSchema.Create(("target", FieldSchema.EntityRef), ("awake", FieldSchema.Bool))),
        ComponentDefinition.Define("game.ListComp", ComponentSchema.Create(("steps", FieldSchema.Array(FieldSchema.F32, 5)))),
        ComponentDefinition.Define("game.FlagComp", ComponentSchema.Create(("isOpen", FieldSchema.U32.Default(1u).Bounds(0, 1)), ("doors", FieldSchema.U32.Bounds(0, 2)))),
        ComponentDefinition.Define("game.TrickComp", ComponentSchema.Create(("tricks", FieldSchema.FlagsOf(("loop", 1u), ("rollOver", 4u)).Default(5u)))),
        ComponentDefinition.Define("game.Radio", ComponentSchema.Create(("band", FieldSchema.EnumOf("sfx", "farAway", "point")))),
        new RenderPathEntry(new Icicle.Gpu.RenderPath("game.noir", [])),
    ]);

    private static JsonObject Light(double intensity) => new() { ["icicle.PointLight"] = new JsonObject { ["intensity"] = intensity } };

    /// <summary>The Inspector of a real App.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public RealAppRig App { get; }
        public InspectorPanel Panel { get; }
        public string? Asset { get; set; }
        public CorePanelTestHarness.MemoryPreferences Preferences { get; } = new();
        /// <summary>What the Editor measures its text with, once a test lays text out.</summary>
        public TextEngine? Text { get; set; }

        private Rig(Dictionary<string, string> files, PluginRef[] plugins)
        {
            App = new RealAppRig(files, plugins);
            Panel = new InspectorPanel(new InspectorPanelOptions(
                App.Main, App.Assets, () => App.Play.Shown, () => App.Selection.Current, () => Asset,
                new EditorFields(new FieldsOptions(() => Panel!.Invalidate(), () => App.Surface, ResizableLabels: true,
                    Measure: text => Text is null ? null : UiText.LayoutUiText(Text, text, null).MaxContentWidth)),
                App.Menus, () => App.Surface, () => { }, () => App.Now,
                Preferences, _ => "main.scene", Cutscenes: App.Cutscenes));
        }

        public static async Task<Rig> StartAsync(Dictionary<string, string>? files = null, params PluginRef[] plugins)
        {
            var rig = new Rig(files ?? new() { [Lamp] = LampText }, [Game, .. plugins]);
            await rig.App.StartAsync();
            rig.App.Show((PanelIds.Inspector, rig.Panel));
            await rig.App.SettleAsync();
            return rig;
        }

        public Task SelectAsync(params string[] ids)
        {
            App.Selection.Set(ids, ids[0]);
            return App.SettleAsync();
        }

        /// <summary>Puts an instance of a Scene in the World of <paramref name="app"/> and waits for its part, <c>&lt;id&gt;/lamp</c>.</summary>
        public async Task PlaceAsync(string id, string scene = Lamp, AppSession? app = null)
        {
            app ??= App.Main;
            await RealAppRig.SpawnAsync(app, id, new JsonObject
            {
                ["icicle.Transform"] = new JsonObject(),
                ["icicle.SceneInstance"] = new JsonObject { ["scene"] = $"icicle.scene:{scene}" },
            });
            await App.UntilAsync(() => App.World(app.Id).FindBySceneId($"{id}/lamp") is not null);
            await App.SettleAsync();
        }

        /// <summary>Gives a light another intensity, as another client of the App would.</summary>
        public async Task ShineAsync(string entity, double intensity)
        {
            await App.Main.CallAsync("world.apply", new JsonObject
            {
                ["ops"] = new JsonArray(new JsonObject { ["op"] = "mutate", ["entity"] = entity, ["components"] = Light(intensity) }),
            });
            await App.SettleAsync();
        }

        public async Task<double> IntensityAsync(string entity) =>
            (await App.ComponentAsync(entity, "icicle.PointLight"))!["intensity"]!.GetValue<double>();

        public UiNode? Card(string component) => App.Tree.FindKey($"card-{component}")?.Node;

        /// <summary>Whether the card of a Component is marked as differing from the Scene.</summary>
        public bool Overridden(string component) => FindNodeByKey(Card(component)!, "head")!.Style!.Border is not null;

        public bool IntensityIsReadOnly =>
            FindNodeByKey(FindNodeByKey(Card("icicle.PointLight")!, "icicle.PointLight/intensity")!, "control")!.Children![0].States?.Disabled == true;

        /// <summary>The first node with a key in a row of the Panel, or in what the row opened.</summary>
        public LaidOutUiNode? InRow(string row, string key) =>
            App.Tree.PaintList.FirstOrDefault(n => n.Id.Contains($"/{row}/", StringComparison.Ordinal) && n.Id.EndsWith($"/{key}", StringComparison.Ordinal));

        /// <summary>The nodes of the Panel in another language.</summary>
        public UiNode In(MessageCatalog messages) => Panel.Build(new BuildContext(CorePanelTestHarness.DefaultTokens(), messages, id => new UiTooltip(id)));

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private static string Label(UiNode root, string row) => FindNodeByKey(FindNodeByKey(root, row)!, "text")!.Text!.PlainText;

    [Fact]
    public async Task OnlyTheMenuOfAnAnimationPlayerOffersToBuildARagdoll()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("figure", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.AnimationPlayer"] = new JsonObject() });
        await rig.SelectAsync("figure");
        bool Offers(string component)
        {
            var head = rig.App.Tree.FindKey($"card-{component}")!;
            rig.App.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 1, head.X + 40, head.Y + 20, 2, 2, Dx: 0.0, Dy: 0.0));
            rig.App.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 1, head.X + 40, head.Y + 20, 2, 0, Dx: 0.0, Dy: 0.0));
            return rig.App.Menus.OpenedContexts[^1].OfType<MenuCommand>().Any(static c => c.Command == "entity.build-ragdoll");
        }

        Assert.True(Offers("icicle.AnimationPlayer"));
        Assert.False(Offers("icicle.Transform"));
    }

    [Fact]
    public async Task ComponentCommandsWriteTheSelectedEntitiesAndCanBeUndone()
    {
        await using var rig = await Rig.StartAsync();
        var app = rig.App;
        async Task RunAsync(string command, string component)
        {
            await app.RunAsync($"inspector.{command}", new JsonObject { ["component"] = component });
            await app.SettleAsync();
        }

        await app.SpawnAsync("e1", Light(12));
        await app.SpawnAsync("e2", Light(20));
        await rig.SelectAsync("e1", "e2");
        Assert.NotNull(rig.Card("icicle.PointLight"));

        await RunAsync("add-component", "icicle.Camera");
        Assert.NotNull(await app.ComponentAsync("e1", "icicle.Camera"));
        Assert.NotNull(await app.ComponentAsync("e2", "icicle.Camera"));
        Assert.NotNull(rig.Card("icicle.Camera"));
        await RunAsync("remove-component", "icicle.Camera");
        Assert.Null(await app.ComponentAsync("e1", "icicle.Camera"));
        Assert.Null(await app.ComponentAsync("e2", "icicle.Camera"));

        await rig.SelectAsync("e1");
        await RunAsync("copy-component", "icicle.PointLight");
        await rig.SelectAsync("e2");
        var before = app.Undo.Position;
        await RunAsync("paste-component-values", "icicle.PointLight");
        Assert.Equal(12.0, await rig.IntensityAsync("e2"));
        // The paste is an undo step: the Undo Position moves (so the Scene reads dirty) and undo restores the old value.
        Assert.NotEqual(before, app.Undo.Position);
        await app.DoAsync(() => app.Undo.UndoAsync());
        Assert.Equal(20.0, await rig.IntensityAsync("e2"));
        Assert.Equal(before, app.Undo.Position);

        await RunAsync("reset-component", "icicle.PointLight");
        Assert.Equal(10.0, await rig.IntensityAsync("e2"));
    }

    [Fact]
    public async Task ALockedInspectorKeepsWhatItShows()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("light", Light(12));
        await rig.App.SpawnAsync("camera", new JsonObject { ["icicle.Camera"] = new JsonObject() });
        await rig.SelectAsync("light");

        await rig.App.RunAsync("inspector.toggle-lock");
        await rig.SelectAsync("camera");
        Assert.True(rig.Panel.IsLocked);
        Assert.NotNull(rig.Card("icicle.PointLight"));

        await rig.App.RunAsync("inspector.toggle-lock", new JsonObject { ["locked"] = false });
        await rig.App.SettleAsync();
        Assert.False(rig.Panel.IsLocked);
        Assert.NotNull(rig.Card("icicle.Camera"));
        Assert.Null(rig.Card("icicle.PointLight"));
    }

    [Theory]
    [InlineData("assets/tex.png", "icicle.texture:assets/tex.png", "300 × 150")]
    [InlineData("assets/sky.hdr", "icicle.envMap:assets/sky.hdr", null)]
    public async Task ATextureIsShownWithTheSizeOfItsFile(string path, string reference, string? size)
    {
        await using var rig = await Rig.StartAsync(new() { [path] = "" });
        if (size is not null) rig.App.Files.SetBytes(path, Picture(300, 150));
        // The engine draws a Texture once it is loaded, and never larger than asked for.
        rig.App.Faked["render.thumbnail"] = _ => size is null || rig.App.World().GetObjectResource(AssetStore.Resource)!.GetInfo(reference)?.State == AssetState.Ready
            ? Drawn()
            : throw new IcicleError(IcicleErrorCodes.BadState, "still loading");

        rig.Asset = path;
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("texture-preview") is not null);
        await rig.App.SettleAsync();

        Assert.Equal(size, rig.App.Tree.FindKey("texture-size")?.Node.Text!.PlainText);
        Assert.Equal(reference, rig.App.Sent("render.thumbnail")[^1]["ref"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheSizeOfATextureThatCouldNotBeReadIsReadAgain()
    {
        await using var rig = await Rig.StartAsync(new() { ["assets/tex.png"] = "" });
        rig.App.Files.SetBytes("assets/tex.png", Picture(300, 150));
        rig.App.Faked["render.thumbnail"] = static _ => Drawn();
        rig.App.Refused = "asset.info";
        rig.Asset = "assets/tex.png";
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("texture-preview") is not null);
        await rig.App.SettleAsync();
        Assert.Null(rig.App.Tree.FindKey("texture-size"));

        rig.App.Refused = null;
        rig.Panel.Invalidate();
        await rig.App.SettleAsync();
        Assert.Equal("300 × 150", rig.App.Tree.FindKey("texture-size")?.Node.Text!.PlainText);
    }

    private static byte[] Picture(int width, int height) => CorePanelTestHarness.EncodeRgbaPng(width, height, new byte[4 * width * height]);

    private static JsonObject Drawn() =>
        new() { ["preview"] = new JsonObject { ["base64"] = Convert.ToBase64String(Picture(4, 2)) }, ["pixelHash"] = "p1" };

    [Fact]
    public async Task InspectorFrameWithAnUnchangedLargeSelectionDoesNotAllocatePerSelectedId()
    {
        await using var rig = await Rig.StartAsync();
        var ids = Enumerable.Range(0, 2_000).Select(static i => $"e{i}").ToArray();
        foreach (var id in ids) rig.App.World().Spawn(CoreComponents.SceneId.Init(id));
        await rig.SelectAsync(ids);

        var allocated = Allocations.Measure(() =>
        {
            for (var i = 0; i < 100; i++) rig.Panel.Frame(default);
        });

        Assert.True(allocated < 64 * 1024, $"100 frames allocated {allocated} bytes");
    }

    [Fact]
    public async Task TheAppsOwnResourcesAreNoSettingsOfTheScene()
    {
        await using var rig = await Rig.StartAsync();
        var held = (await rig.App.Main.CallAsync("world.get_resources"))!["resources"]!.AsObject();
        Assert.NotNull(rig.Card("icicle.GlobalIllumination"));
        foreach (var own in new[] { "icicle.Time", "icicle.FixedTime", "icicle.Rng" })
        {
            Assert.True(held.ContainsKey(own), own);
            Assert.Null(rig.Card(own));
        }
    }

    [Fact]
    public async Task ResourcesOfTheSceneAreNamedInTheLanguageOfTheEditor()
    {
        await using var rig = await Rig.StartAsync();

        var zh = rig.In(MessageCatalog.ZhCn);
        var title = FindNodeByKey(FindNodeByKey(zh, "card-icicle.GlobalIllumination")!, "title")!.Text!;
        Assert.Equal(("全局光照", false), (title.PlainText, title.Verbatim));
        var label = FindNodeByKey(FindNodeByKey(zh, "icicle.GlobalIllumination/relocationEnabled")!, "label")!;
        var text = FindNodeByKey(label, "text")!.Text!;
        Assert.Equal(("探针重定位", false), (text.PlainText, text.Verbatim));
        Assert.Equal("探针重定位", label.Tooltip!.Title);
        Assert.Equal(["relocationEnabled"], label.Tooltip.Data);
        Assert.Equal("调试探针半径", Label(zh, "icicle.GlobalIllumination/debugProbeRadius"));

        var en = rig.In(MessageCatalog.EnUs);
        Assert.Equal("Global Illumination", FindNodeByKey(FindNodeByKey(en, "card-icicle.GlobalIllumination")!, "title")!.Text!.PlainText);
        Assert.Equal("Probe Relocation", Label(en, "icicle.GlobalIllumination/relocationEnabled"));

        var xa = FindNodeByKey(FindNodeByKey(rig.In(MessageCatalog.EnXa), "card-icicle.GlobalIllumination")!, "title")!.Text!;
        Assert.StartsWith("［", xa.PlainText);
        Assert.False(xa.Verbatim);
    }

    [Fact]
    public async Task ComponentsAreNamedInTheLanguageOfTheEditorAndThoseOfAGameByTheirId()
    {
        await using var rig = await Rig.StartAsync();
        var components = Light(12);
        components["game.CustomComp"] = new JsonObject { ["myCustomProp"] = 42.0 };
        await rig.App.SpawnAsync("e1", components);
        await rig.SelectAsync("e1");
        var zh = rig.In(MessageCatalog.ZhCn);

        void Reads(string component, string title, string field, string label, bool verbatim)
        {
            var card = FindNodeByKey(zh, $"card-{component}")!;
            var name = FindNodeByKey(card, "title")!.Text!;
            Assert.Equal((title, verbatim), (name.PlainText, name.Verbatim));
            var row = FindNodeByKey(FindNodeByKey(card, $"{component}/{field}")!, "label")!;
            var text = FindNodeByKey(row, "text")!.Text!;
            Assert.Equal((label, verbatim), (text.PlainText, text.Verbatim));
            Assert.Equal(label, row.Tooltip!.Title);
            Assert.Equal([field], row.Tooltip.Data);
        }

        Reads("icicle.PointLight", "点光源", "range", "照射范围", verbatim: false);
        Reads("game.CustomComp", "Custom Comp", "myCustomProp", "My Custom Prop", verbatim: true);
    }

    [Fact]
    public async Task AComponentToAddIsFoundByItsNameAndByItsId()
    {
        await using var rig = await Rig.StartAsync();
        var app = rig.App;
        await app.SpawnAsync("e1", Light(12));
        await rig.SelectAsync("e1");
        QuickPickSpec<JsonObject>? offered = null;
        app.Services.OnQuickPick = spec =>
        {
            offered = (QuickPickSpec<JsonObject>)spec;
            return (false, null);
        };
        await app.TryAsync("inspector.add-component", source: CommandSource.Button, interactive: true);

        QuickPickItem<JsonObject> Item(string id) => offered!.Items.Single(i => i.Id == id);
        Assert.Equal(("相机", "Camera"), (Item("icicle.Camera").Label(MessageCatalog.ZhCn), Item("icicle.Camera").Label(MessageCatalog.EnUs)));
        Assert.Equal("icicle.Camera", Item("icicle.Camera").Keys!(MessageCatalog.ZhCn));
        Assert.Equal("Other Comp", Item("game.OtherComp").Label(MessageCatalog.ZhCn));
        Assert.Equal("game.OtherComp", Item("game.OtherComp").Keys!(MessageCatalog.ZhCn));

        var palette = new CommandPalette(new StubPaletteHost(app.Registry));
        _ = palette.QuickPickAsync(offered!);
        UiNode Build() => palette.Node(new BuildContext(CorePanelTestHarness.DefaultTokens(), MessageCatalog.ZhCn, id => new UiTooltip(id)))!;
        var input = FindNodeByKey(Build(), "field")!.TextInput!;
        foreach (var typed in new[] { "icicle.Camera", "相机" })
        {
            input.OnChange!(typed);
            Build();
            Assert.Equal("icicle.Camera", palette.Highlight);
        }
        palette.Dismiss();
    }

    [Fact]
    public async Task ACopyAndAnEditNameWhatTheyDidInTheLanguageOfTheEditor()
    {
        await using var rig = await Rig.StartAsync();
        var app = rig.App;
        await app.SpawnAsync("e1", Light(12));
        await rig.SelectAsync("e1");

        await app.RunAsync("inspector.copy-component", new JsonObject { ["component"] = "icicle.PointLight" });
        var receipt = Assert.Single(app.Services.Receipts);
        Assert.Equal(("已复制 点光源", "Copied Point Light"), (receipt(MessageCatalog.ZhCn), receipt(MessageCatalog.EnUs)));

        app.Surface!.Focus(app.Tree.PaintList.First(static n => n.Id.EndsWith("/icicle.PointLight/range/control/icicle.PointLight/range", StringComparison.Ordinal)).Id);
        app.Key("ArrowUp");
        await app.SettleAsync();
        var undo = app.Undo.UndoLabel!;
        Assert.Equal(("更改 照射范围", "Change Range"), (undo(MessageCatalog.ZhCn), undo(MessageCatalog.EnUs)));
    }

    [Fact]
    public async Task TheParametersOfAMaterialAreNamedInTheLanguageOfTheEditor()
    {
        const string path = "assets/wood.material";
        await using var rig = await Rig.StartAsync(new() { [path] = "shadingModel = \"icicle.pbr@2\"\n[params]\nroughnessFactor = 0.4\n" });
        rig.Asset = path;
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey($"{path}/renderState") is not null);

        var zh = rig.In(MessageCatalog.ZhCn);
        var color = FindNodeByKey(FindNodeByKey(zh, $"{path}/params/baseColorFactor")!, "label")!;
        var text = FindNodeByKey(color, "text")!.Text!;
        Assert.Equal(("基础颜色", false), (text.PlainText, text.Verbatim));
        Assert.Equal("Linear RGBA.", color.Tooltip!.Description);
        Assert.Equal(["baseColorFactor"], color.Tooltip.Data);
        Assert.Equal("粗糙度", Label(zh, $"{path}/params/roughnessFactor"));

        var head = FindNodeByKey(FindNodeByKey(zh, $"{path}/renderState")!, "head")!;
        Assert.Equal(("渲染状态", false), (FindNodeByKey(head, "label")!.Text!.PlainText, FindNodeByKey(head, "label")!.Text!.Verbatim));
        Assert.Equal(["renderState"], head.Tooltip!.Data);
        head.OnClick!(new UiPointerEvent("h", "h", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
        Assert.Equal("透明模式", Label(rig.In(MessageCatalog.ZhCn), $"{path}/renderState/alphaMode"));
    }

    /// <summary>The Panel in a tree of its own, with real text, laid out at a width without building it again.</summary>
    private static async Task<Func<double, UiTree>> LaidOutAsync(Rig rig)
    {
        rig.Text = await TextEngine.LoadAsync();
        rig.Panel.Invalidate();
        var (tokens, panel) = (CorePanelTestHarness.DefaultTokens(), rig.Panel);
        var tree = new UiTree(
            ui => new UiNode
            {
                Key = "root",
                Style = new UiStyle { Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100), FlexDirection = FlexDirection.Column },
                Children =
                [
                    ui.Memo("panel:inspector", [tokens, panel.Version], () => panel.Build(new BuildContext(tokens, MessageCatalog.EnUs, id => new UiTooltip(id), ui))),
                ],
            },
            height: 900) { CheckBoundaries = true };
        return width =>
        {
            tree.Width = width;
            tree.Invalidate();
            tree.Build();
            tree.Layout(rig.Text);
            return tree;
        };
    }

    /// <summary>Where the fields of some rows start, from the left edge of the Panel.</summary>
    private static double[] Starts(UiTree tree, params string[] rows) =>
        [.. rows.Select(row => tree.PaintList.Single(n => n.Id.EndsWith($"/{row}/control", StringComparison.Ordinal)).X)];

    [Fact]
    public async Task TheFieldsOfAllCardsAndGroupsStartOnOneLine()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("e1", new JsonObject
        {
            ["game.LabelComp"] = new JsonObject(), ["game.LongComp"] = new JsonObject(), ["game.ListComp"] = new JsonObject(), ["icicle.PointLight"] = new JsonObject(),
        });
        await rig.SelectAsync("e1");
        rig.App.Click(FindNode(rig, "game.ListComp/steps", "head").Id);
        await rig.App.SettleAsync();
        var layout = await LaidOutAsync(rig);

        foreach (var width in new[] { 300.0, 380.0, 600.0 })
        {
            var starts = Starts(layout(width), "game.LabelComp/a", "game.LabelComp/speed", "game.LongComp/howFastTheWaterRisesInTheCave", "game.ListComp/steps/0", "icicle.PointLight/intensity");
            Assert.All(starts, x => Assert.Equal(starts[0], x, 3));
        }

        // A wide Panel does not take the fields far away from their labels, and short labels take only what they need.
        Assert.InRange(Starts(layout(900.0), "game.LabelComp/a")[0], 200.0, 280.0);
        await rig.App.SpawnAsync("e2", new JsonObject { ["game.LabelComp"] = new JsonObject() });
        await rig.SelectAsync("e2");
        Assert.InRange(Starts(layout(380.0), "game.LabelComp/a")[0], 70.0, 90.0);
    }

    private static LaidOutUiNode FindNode(Rig rig, string row, string key) => rig.InRow(row, key) ?? throw new InvalidOperationException($"No {key} in {row}.");

    [Fact]
    public async Task ALongLabelStaysInItsLineAndIsCutOnlyWhereItHasNoRoom()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("e1", new JsonObject { ["game.LongComp"] = new JsonObject(), ["game.LabelComp"] = new JsonObject() });
        await rig.SelectAsync("e1");
        var layout = await LaidOutAsync(rig);

        foreach (var (width, cut) in new[] { (260.0, true), (420.0, false) })
        {
            var tree = layout(width);
            LaidOutUiNode At(string row, string key) => tree.PaintList.Single(n => n.Id.EndsWith($"/{row}/{key}", StringComparison.Ordinal));
            const string longRow = "game.LongComp/howFastTheWaterRisesInTheCave";
            var (text, one, box) = (At(longRow, "label/text"), At("game.LabelComp/a", "label/text"), At(longRow, "control"));
            Assert.Equal(cut, tree.CutText(text) is not null);
            Assert.Equal(one.Height, text.Height);
            Assert.True(text.X + text.Width <= box.X && box.Width >= 96.0);
            Assert.Contains("howFastTheWaterRisesInTheCave", At(longRow, "label").Node.Tooltip!.Data!);
        }
    }

    [Fact]
    public async Task EveryFieldEndsWhereTheHeadOfItsCardDoes()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("e1", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.SpotLight"] = new JsonObject(), ["game.LongComp"] = new JsonObject() });
        await rig.SelectAsync("e1");
        var layout = await LaidOutAsync(rig);

        // From the least width of the Panel on.
        foreach (var width in new[] { PanelCatalog.Get(PanelIds.Inspector).MinWidth, 300.0, 420.0 })
        {
            var tree = layout(width);
            var head = tree.PaintList.Single(static n => n.Id.EndsWith("/card-icicle.Transform/head", StringComparison.Ordinal));
            var fields = tree.PaintList.Where(static n => n.Node.Key == "control").ToArray();
            Assert.True(fields.Length > 6);
            Assert.All(fields, field => Assert.Equal((field.Id, head.X + head.Width), (field.Id, Math.Round(field.X + field.Width, 3))));
        }
    }

    [Fact]
    public async Task TheLineBetweenLabelsAndFieldsIsDraggedForAllCardsAndRemembered()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("e1", new JsonObject { ["game.LabelComp"] = new JsonObject(), ["game.ListComp"] = new JsonObject() });
        await rig.SelectAsync("e1");
        rig.App.Click(FindNode(rig, "game.ListComp/steps", "head").Id);
        await rig.App.SettleAsync();
        double[] Now() => Starts(rig.App.Tree, "game.LabelComp/a", "game.LabelComp/speed", "game.ListComp/steps/0");
        var before = Now()[0];

        async Task DragAsync(string row, double by)
        {
            var at = FindNode(rig, row, "split");
            var (x, y) = (at.X + at.Width / 2.0, at.Y + at.Height / 2.0);
            rig.App.Pointer(PointerPhase.Down, x, y);
            rig.App.Pointer(PointerPhase.Move, x + by, y, by);
            await rig.App.SettleAsync();
            rig.App.Pointer(PointerPhase.Up, x + by, y);
            await rig.App.SettleAsync();
        }

        await DragAsync("game.LabelComp/a", 30.0);
        Assert.All(Now(), x => Assert.Equal(before + 30.0, x, 1));
        // From a row further in it goes as far.
        await DragAsync("game.ListComp/steps/0", -20.0);
        Assert.All(Now(), x => Assert.Equal(before + 10.0, x, 1));

        var saved = rig.Preferences.Settings;
        Assert.InRange(saved["inspector"]!["labelWidth"]!.GetValue<double>(), 60.0, 200.0);
        rig.Panel.Configure([]);
        await rig.App.SettleAsync();
        Assert.Equal(before, Now()[0], 1);
        rig.Panel.Configure(saved);
        await rig.App.SettleAsync();
        Assert.Equal(before + 10.0, Now()[0], 1);

        // Neither side is dragged away.
        await DragAsync("game.LabelComp/a", 900.0);
        Assert.InRange(FindNode(rig, "game.LabelComp/a", "control").Width, 95.0, 97.0);
        await DragAsync("game.LabelComp/a", -900.0);
        Assert.InRange(FindNode(rig, "game.LabelComp/a", "label").Width, 55.0, 57.0);

        // A double click puts it back.
        var split = FindNode(rig, "game.LabelComp/a", "split");
        for (var i = 0; i < 2; i++) rig.App.Click(split.Id);
        await rig.App.SettleAsync();
        Assert.Equal(before, Now()[0], 1);
        Assert.False(rig.Preferences.Settings["inspector"]!.AsObject().ContainsKey("labelWidth"));
    }

    [Fact]
    public async Task ANumberThatIsOnlyZeroOrOneIsACheckbox()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("e1", new JsonObject { ["game.FlagComp"] = new JsonObject() });
        await rig.SelectAsync("e1");
        Assert.Null(rig.InRow("game.FlagComp/doors", "check"));

        async Task<uint> ClickAsync()
        {
            rig.App.Click(FindNode(rig, "game.FlagComp/isOpen", "check").Id);
            await rig.App.SettleAsync();
            return (await rig.App.ComponentAsync("e1", "game.FlagComp"))!["isOpen"]!.GetValue<uint>();
        }

        Assert.Equal(UiCheckedState.Checked, FindNode(rig, "game.FlagComp/isOpen", "check").Node.States!.Checked);
        Assert.Null(rig.InRow("game.FlagComp/isOpen", "reset"));
        Assert.Equal(0u, await ClickAsync());
        Assert.Equal(UiCheckedState.Unchecked, FindNode(rig, "game.FlagComp/isOpen", "check").Node.States!.Checked);
        Assert.NotNull(rig.InRow("game.FlagComp/isOpen", "reset"));
        Assert.Equal(1u, await ClickAsync());
        await rig.App.DoAsync(() => rig.App.Undo.UndoAsync());
        Assert.Equal(0u, (await rig.App.ComponentAsync("e1", "game.FlagComp"))!["isOpen"]!.GetValue<uint>());
    }

    private const string Tricks = "game.TrickComp/tricks";

    /// <summary>What a field of flags shows while it is closed.</summary>
    private static string Shown(UiNode root, string row) => FindNodeByKey(FindNodeByKey(root, row)!, "value")!.Text!.PlainText;

    private static async Task<uint> TricksAsync(Rig rig, string entity) =>
        (await rig.App.ComponentAsync(entity, "game.TrickComp"))!["tricks"]!.GetValue<uint>();

    private static UiCheckedState? CheckedOf(Rig rig, uint bit) => FindNode(rig, Tricks, $"{bit}").Node.States!.Checked;

    private static Task ClickAsync(Rig rig, string key)
    {
        rig.App.Click(FindNode(rig, Tricks, key).Id);
        return rig.App.SettleAsync();
    }

    [Fact]
    public async Task FlagsAreNamedInTheFieldAndSwitchedOneByOneInItsList()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("e1", new JsonObject { ["game.TrickComp"] = new JsonObject() });
        await rig.SelectAsync("e1");
        string Now() => Shown(rig.In(MessageCatalog.EnUs), Tricks);

        Assert.Equal("Loop, Roll Over", Now());
        Assert.Equal("循环, Roll Over", Shown(rig.In(MessageCatalog.ZhCn), Tricks));
        Assert.Null(rig.InRow(Tricks, "reset"));

        await ClickAsync(rig, "select");
        Assert.Equal((UiCheckedState.Checked, UiCheckedState.Checked), (CheckedOf(rig, 1), CheckedOf(rig, 4)));
        await ClickAsync(rig, "1");
        Assert.Equal((4u, "Roll Over"), (await TricksAsync(rig, "e1"), Now()));
        // The list stays, for the next one.
        Assert.Equal((UiCheckedState.Unchecked, UiCheckedState.Checked), (CheckedOf(rig, 1), CheckedOf(rig, 4)));
        await ClickAsync(rig, "4");
        Assert.Equal((0u, "None"), (await TricksAsync(rig, "e1"), Now()));

        // Each switch is a step of its own.
        await rig.App.DoAsync(() => rig.App.Undo.UndoAsync());
        Assert.Equal(4u, await TricksAsync(rig, "e1"));
        rig.App.Key("Escape");
        await rig.App.SettleAsync();
        Assert.Null(rig.InRow(Tricks, "4"));
        await ClickAsync(rig, "reset");
        Assert.Equal((5u, "Loop, Roll Over"), (await TricksAsync(rig, "e1"), Now()));
        Assert.Null(rig.InRow(Tricks, "reset"));
    }

    [Fact]
    public async Task ABitWithoutANameIsShownAndKept()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("e1", new JsonObject { ["game.TrickComp"] = new JsonObject { ["tricks"] = 1u | 64u | (1u << 31) } });
        await rig.SelectAsync("e1");

        Assert.Equal("Loop, 2147483712", Shown(rig.In(MessageCatalog.EnUs), Tricks));
        await ClickAsync(rig, "select");
        await ClickAsync(rig, "1");
        await ClickAsync(rig, "4");
        Assert.Equal(4u | 64u | (1u << 31), await TricksAsync(rig, "e1"));
        await ClickAsync(rig, "2147483712");
        Assert.Equal(4u, await TricksAsync(rig, "e1"));
    }

    [Fact]
    public async Task AFlagOfSeveralEntitiesIsSwitchedAlikeInAllAndLeavesTheirOthers()
    {
        await using var rig = await Rig.StartAsync();
        foreach (var (id, tricks) in new[] { ("e1", 1u), ("e2", 4u | 64u) })
            await rig.App.SpawnAsync(id, new JsonObject { ["game.TrickComp"] = new JsonObject { ["tricks"] = tricks } });
        await rig.SelectAsync("e1", "e2");
        async Task<(uint, uint)> BothAsync() => (await TricksAsync(rig, "e1"), await TricksAsync(rig, "e2"));

        Assert.Equal("—", Shown(rig.In(MessageCatalog.EnUs), Tricks));
        await ClickAsync(rig, "select");
        Assert.Equal((UiCheckedState.Mixed, UiCheckedState.Mixed, UiCheckedState.Mixed), (CheckedOf(rig, 1), CheckedOf(rig, 4), CheckedOf(rig, 64)));
        await ClickAsync(rig, "1");
        Assert.Equal((1u, 1u | 4u | 64u), await BothAsync());
        Assert.Equal((UiCheckedState.Checked, UiCheckedState.Mixed), (CheckedOf(rig, 1), CheckedOf(rig, 4)));
        await ClickAsync(rig, "1");
        Assert.Equal((0u, 4u | 64u), await BothAsync());
        await rig.App.DoAsync(() => rig.App.Undo.UndoAsync());
        await rig.App.DoAsync(() => rig.App.Undo.UndoAsync());
        Assert.Equal((1u, 4u | 64u), await BothAsync());
    }

    [Fact]
    public async Task FlagsAreCopiedAsTheirSumAndPasted()
    {
        await using var rig = await Rig.StartAsync();
        const uint high = 4u | (1u << 31);
        await rig.App.SpawnAsync("e1", new JsonObject { ["game.TrickComp"] = new JsonObject { ["tricks"] = high } });
        await rig.SelectAsync("e1");
        JsonObject Field() => new() { ["field"] = Tricks };

        var copied = await rig.App.RunAsync("inspector.copy-value", Field());
        Assert.Equal("2147483652", copied!["text"]!.GetValue<string>());
        await rig.App.RunAsync("inspector.reset-value", Field());
        await rig.App.SettleAsync();
        Assert.Equal(5u, await TricksAsync(rig, "e1"));
        await rig.App.RunAsync("inspector.paste-value", Field());
        await rig.App.SettleAsync();
        Assert.Equal(high, await TricksAsync(rig, "e1"));

        var refused = await rig.App.TryAsync("inspector.paste-value", new JsonObject { ["field"] = Tricks, ["text"] = "loop" });
        Assert.Contains("1 for loop, 4 for rollOver", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEntityIsCopiedAndPastedByItsName()
    {
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("thief");
        await rig.App.SpawnAsync("guard", new JsonObject { ["game.Watch"] = new JsonObject() });
        await rig.SelectAsync("guard");
        async Task<string> PasteAsync(string text)
        {
            await rig.App.RunAsync("inspector.paste-value", new JsonObject { ["field"] = "game.Watch/target", ["text"] = text });
            await rig.App.SettleAsync();
            return (await rig.App.RunAsync("inspector.copy-value", new JsonObject { ["field"] = "game.Watch/target" }))!["text"]!.GetValue<string>();
        }
        async Task<Entity> TargetAsync() =>
            ValueCodec.TryDecodeEntityId((await rig.App.ComponentAsync("guard", "game.Watch"))!["target"], out var target) ? target : throw new InvalidOperationException("It names no Entity.");

        Assert.Equal("thief", await PasteAsync("thief"));
        Assert.Equal(rig.App.World().FindBySceneId("thief"), await TargetAsync());
        Assert.Equal("", await PasteAsync(""));
        Assert.True((await TargetAsync()).IsNone);

        var refused = await rig.App.TryAsync("inspector.paste-value", new JsonObject { ["field"] = "game.Watch/target", ["text"] = "nobody" });
        Assert.Equal("\"nobody\" can't go in Target: no Entity has this name.", refused.Message);
    }

    [Fact]
    public async Task AFieldThatCannotBeEditedOffersOnlyToCopyIt()
    {
        await using var rig = await Rig.StartAsync();
        await SpawnZoneAsync(rig);
        await rig.App.SpawnAsync("light", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.PointLight"] = new JsonObject() });
        await rig.App.UntilAsync(() => rig.App.Main.LastIndex!.EntityOf("zone/lamp") is not null);
        string[] Offered()
        {
            var label = FindNode(rig, "icicle.PointLight/intensity", "label");
            rig.App.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 1, label.X + 4, label.Y + 4, 2, 2, Dx: 0.0, Dy: 0.0));
            rig.App.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 1, label.X + 4, label.Y + 4, 2, 0, Dx: 0.0, Dy: 0.0));
            return [.. rig.App.Menus.OpenedContexts[^1].OfType<MenuCommand>().Select(static c => c.Command["inspector.".Length..])];
        }

        await rig.SelectAsync("light");
        Assert.Equal(["reset-value", "copy-value", "paste-value", "copy-field-path"], Offered());
        await rig.SelectAsync("zone/lamp");
        Assert.Equal(["copy-value", "copy-field-path"], Offered());
        foreach (var (command, args) in new[] { ("reset-value", new JsonObject()), ("paste-value", new JsonObject { ["text"] = "3" }) })
        {
            args["field"] = "icicle.PointLight/intensity";
            var refused = await rig.App.TryAsync($"inspector.{command}", args);
            Assert.Equal((false, "Intensity can't be edited here."), (refused.Ok, refused.Message));
        }
    }

    [Fact]
    public void AListOfFlagsHasARowForEach()
    {
        var turns = InspectorSchema.FieldsOf(ComponentSchema.Create(("turns", FieldSchema.Array(FieldSchema.FlagsOf(("spin", 1u)), 2))).ToJsonSchema("game.Turns")).Single();
        var rows = Assert.IsType<GroupFieldShape>(turns.Shape).Fields;
        Assert.Equal(2, rows.Length);
        Assert.All(rows, static row => Assert.Equal(("spin", 1L), Assert.IsType<FlagsFieldShape>(row.Shape).Flags.Single()));
    }

    [Fact]
    public async Task AValueOfAnEnumIsShownByItsNameAndWrittenAsTheWordOfTheFile()
    {
        const string band = "game.Radio/band";
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("e1", new JsonObject { ["game.Radio"] = new JsonObject() });
        await rig.SelectAsync("e1");
        async Task<string> WrittenAsync() => (await rig.App.ComponentAsync("e1", "game.Radio"))!["band"]!.GetValue<string>();

        Assert.Equal("SFX", Shown(rig.In(MessageCatalog.EnUs), band));
        Assert.Equal("音效", Shown(rig.In(MessageCatalog.ZhCn), band));

        rig.App.Click(FindNode(rig, band, "select").Id);
        await rig.App.SettleAsync();
        // What a game calls its own is not mixed up with a field of the engine, such as the "Target Point" of an eye.
        Assert.Equal(["SFX", "Far Away", "Point"], new[] { "sfx", "farAway", "point" }.Select(word => FindNode(rig, band, word).Node.Text!.PlainText));
        rig.App.Click(FindNode(rig, band, "farAway").Id);
        await rig.App.SettleAsync();
        Assert.Equal(("farAway", "Far Away"), (await WrittenAsync(), Shown(rig.In(MessageCatalog.ZhCn), band)));

        var copied = await rig.App.RunAsync("inspector.copy-value", new JsonObject { ["field"] = band });
        Assert.Equal("farAway", copied!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheRenderPathOfACameraIsPickedFromTheRegisteredOnes()
    {
        const string path = "icicle.Camera/path";
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("eye", new JsonObject { ["icicle.Camera"] = new JsonObject() });
        await rig.SelectAsync("eye");

        Assert.Equal("3D · Forward+", Shown(rig.In(MessageCatalog.ZhCn), path));
        rig.App.Click(FindNode(rig, path, "select").Id);
        await rig.App.SettleAsync();
        // One that a game registers has no name but its id.
        Assert.Equal(["3D · Deferred", "2D", "game.noir"], new[] { "icicle.deferred", "icicle.2d", "game.noir" }.Select(id => FindNode(rig, path, id).Node.Text!.PlainText));
        rig.App.Click(FindNode(rig, path, "game.noir").Id);
        await rig.App.SettleAsync();
        Assert.Equal("game.noir", (await rig.App.ComponentAsync("eye", "icicle.Camera"))!["path"]!.GetValue<string>());
    }

    /// <summary>As a Rotation is, whatever the engine keeps it in.</summary>
    [Fact]
    public async Task AnAngleIsShownAndTypedInDegrees()
    {
        const string angle = "icicle.SpotLight/outerAngle";
        await using var rig = await Rig.StartAsync();
        await rig.App.SpawnAsync("e1", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.SpotLight"] = new JsonObject { ["outerAngle"] = 0.7853982 } });
        await rig.SelectAsync("e1");
        async Task<double> KeptAsync() => (await rig.App.ComponentAsync("e1", "icicle.SpotLight"))!["outerAngle"]!.GetValue<double>();
        async Task TypeAsync(string text)
        {
            await rig.App.RunAsync("inspector.paste-value", new JsonObject { ["field"] = angle, ["text"] = text });
            await rig.App.SettleAsync();
        }

        Assert.Equal("45.0°", Shown(rig.In(MessageCatalog.EnUs), angle));
        Assert.Equal("45", (await rig.App.RunAsync("inspector.copy-value", new JsonObject { ["field"] = angle }))!["text"]!.GetValue<string>());
        await TypeAsync("30");
        Assert.Equal(0.5235988, await KeptAsync());
        Assert.Equal("30.0°", Shown(rig.In(MessageCatalog.EnUs), angle));
        await rig.App.RunAsync("inspector.reset-value", new JsonObject { ["field"] = angle });
        await rig.App.SettleAsync();
        Assert.Equal(0.55, await KeptAsync());

        rig.App.Click(FindNode(rig, angle, "value").Id);
        await rig.App.SettleAsync();
        rig.App.Key("a", InputModifier.Control);
        rig.App.Type("90");
        rig.App.Key("Enter");
        await rig.App.SettleAsync();
        // The most that the light takes, 1.56 rad.
        Assert.Equal((1.56, "89.381°"), (await KeptAsync(), Shown(rig.In(MessageCatalog.EnUs), angle)));
    }

    [Fact]
    public async Task AnAngleThatSeveralEntitiesHaveAlikeIsShownAndTypedForAllAndTheirOthersStay()
    {
        const string rotation = "icicle.Transform/rotation";
        await using var rig = await Rig.StartAsync();
        // 30° about X, with Y at the pole and half way to it.
        await SpawnTurnedAsync(rig, "up", 0.18301271, 0.6830127, -0.18301271, 0.6830127);
        await SpawnTurnedAsync(rig, "half", 0.23868318, 0.3735341, -0.100088164, 0.8907777);
        await rig.SelectAsync("up", "half");
        string[] Angles() => [.. Enumerable.Range(0, 3).Select(axis => Shown(rig.In(MessageCatalog.EnUs), $"{rotation}.{axis}"))];
        async Task<string[]> OfAsync(string id)
        {
            await rig.SelectAsync(id);
            return Angles();
        }

        Assert.Equal(["30.0°", "—", "0.0°"], Angles());
        rig.App.Click(FindNode(rig, $"{rotation}.0", "value").Id);
        await rig.App.SettleAsync();
        rig.App.Key("a", InputModifier.Control);
        rig.App.Type("31");
        rig.App.Key("Enter");
        await rig.App.SettleAsync();
        Assert.Equal(["31.0°", "90.0°", "0.0°"], await OfAsync("up"));
        Assert.Equal(["31.0°", "45.5°", "0.0°"], await OfAsync("half"));
    }

    [Fact]
    public async Task AnglesWithManyDecimalsTakeNoMoreToShowOfManyEntitiesThanRoundOnes()
    {
        await using var rig = await Rig.StartAsync();
        async Task<long> AllocatedAsync(string name, Func<int, double> degrees)
        {
            var ids = Enumerable.Range(0, 200).Select(i => $"{name}{i}").ToArray();
            for (var i = 0; i < ids.Length; i++)
            {
                var (sin, cos) = Math.SinCos(degrees(i) * Math.PI / 360.0);
                await SpawnTurnedAsync(rig, ids[i], 0.0, sin, 0.0, cos);
            }
            await rig.SelectAsync(ids);
            Assert.Equal("—", Shown(rig.In(MessageCatalog.EnUs), "icicle.Transform/rotation.1"));
            return Allocations.Measure(() => rig.In(MessageCatalog.EnUs));
        }

        var round = await AllocatedAsync("round", static i => i * 0.5);
        var many = await AllocatedAsync("many", static i => i * 0.4567891);
        Assert.True(many < round * 1.15, $"{many} bytes, and {round} of round ones");
    }

    private static Task SpawnTurnedAsync(Rig rig, string id, params double[] rotation) =>
        rig.App.SpawnAsync(id, new JsonObject { ["icicle.Transform"] = new JsonObject { ["rotation"] = new JsonArray([.. rotation.Select(static part => (JsonNode)part)]) } });

    [Theory]
    [InlineData("rad", "°")]
    [InlineData("rad/s", "°/s")]
    public void TheBoundsOfAnAngleAreInDegreesToo(string kept, string shown)
    {
        var fields = InspectorSchema.FieldsOf(ComponentSchema.Create(
            ("one", FieldSchema.F32.Bounds(0, Math.PI).Unit(kept)), ("three", FieldSchema.Vec3f.Unit(kept))).ToJsonSchema("game.Turns"));
        var one = Assert.IsType<NumberFieldShape>(fields[0].Shape).Spec;
        Assert.Equal((shown, 0.0, 180.0), (one.Unit, one.Min!.Value, Math.Round(one.Max!.Value, 4)));
        Assert.Equal(shown, Assert.IsType<VectorFieldShape>(fields[1].Shape).Each.Spec.Unit);
    }

    [Fact]
    public async Task EveryNumberOfATransformIsShownInFull()
    {
        await using var rig = await Rig.StartAsync();
        await rig.SelectAsync(await SpawnedAsync("near", 0.625, -12.345, 1.5));
        var layout = await LaidOutAsync(rig);

        async Task<string> SpawnedAsync(string id, params double[] at)
        {
            await rig.App.SpawnAsync(id, new JsonObject
            {
                // Its label takes as much as a label may.
                ["game.LongComp"] = new JsonObject(),
                ["icicle.Transform"] = new JsonObject
                {
                    ["translation"] = new JsonArray([.. at.Select(v => (JsonNode)v)]),
                    ["rotation"] = new JsonArray(0.1, 0.7, 0.1, 0.7),
                    ["scale"] = new JsonArray(1.125, 1, 1),
                },
            });
            return id;
        }

        // How many lines the numbers of a row take beside its label.
        int Lines(double width, string row)
        {
            var tree = layout(width);
            var numbers = tree.PaintList.Where(n => n.Id.Contains("/icicle.Transform/", StringComparison.Ordinal) && n.Id.EndsWith("/value", StringComparison.Ordinal)).ToArray();
            Assert.Equal(9, numbers.Length);
            Assert.Empty(numbers.Select(tree.CutText).OfType<UiTooltip>().Select(cut => $"{cut.Title} at {width}"));
            Assert.All(numbers, n => Assert.True(n.X + n.Width < width));
            var label = tree.PaintList.Single(n => n.Id.EndsWith($"/icicle.Transform/{row}/label", StringComparison.Ordinal));
            var own = numbers.Where(n => n.Id.Contains($"/{row}/", StringComparison.Ordinal)).ToArray();
            Assert.All(own, n => Assert.True(n.X > label.X + label.Width));
            return own.Select(static n => n.Y).Distinct().Count();
        }

        foreach (var width in new[] { 260.0, 320.0, 420.0 })
        {
            foreach (var row in new[] { "translation", "rotation", "scale" }) Assert.Equal(1, Lines(width, row));
        }
        await rig.SelectAsync(await SpawnedAsync("far", -1234.567, 0.625, 98765.432));
        Assert.True(Lines(320.0, "translation") > 1);
        Assert.Equal(1, Lines(320.0, "scale"));
        Assert.Equal(1, Lines(700.0, "translation"));

        // Labels that the user has made wide leave the numbers their line too.
        await rig.SelectAsync("near");
        rig.Panel.Configure(new JsonObject { ["inspector"] = new JsonObject { ["labelWidth"] = 400.0 } });
        await rig.App.SettleAsync();
        foreach (var width in new[] { 260.0, 420.0 }) Assert.Equal(1, Lines(width, "translation"));
    }

    [Fact]
    public async Task TheRowsKeepClearOfBothEdgesOfThePanel()
    {
        const string material = "assets/wood.material";
        await using var rig = await Rig.StartAsync(new() { [material] = "shadingModel = \"icicle.pbr@2\"\n[params]\nroughnessFactor = 0.4\n" });
        await rig.App.SpawnAsync("e1", Light(12));
        await rig.SelectAsync("e1");

        void AssertClear(string row)
        {
            var panel = rig.App.Tree.FindKey(PanelIds.Inspector)!;
            var (label, reset, control) = (rig.InRow(row, "label")!, rig.InRow(row, "reset")!, rig.InRow(row, "control")!);
            // The fields end where the heads of the cards do, and what resets one is beside its label.
            Assert.Equal((12.0, 8.0), (label.X - panel.X, panel.X + panel.Width - (control.X + control.Width)));
            Assert.True(reset.X + reset.Width <= control.X);
        }

        AssertClear("icicle.PointLight/intensity");
        rig.Asset = material;
        await rig.App.UntilAsync(() => rig.InRow($"{material}/params/roughnessFactor", "reset") is not null);
        AssertClear($"{material}/params/roughnessFactor");
    }

    [Fact]
    public async Task APartOfASceneInstanceIsEditedAsAnOverrideThatCanBeRevertedOrWrittenToTheScene()
    {
        await using var rig = await Rig.StartAsync();
        var app = rig.App;
        await rig.PlaceAsync("prop");
        await rig.ShineAsync("prop/lamp", 25);

        await rig.SelectAsync("prop/lamp");
        Assert.True(rig.Overridden("icicle.PointLight"));
        Assert.False(rig.Overridden("icicle.Transform"));
        Assert.False(rig.IntensityIsReadOnly);
        Assert.NotNull(app.Tree.FindKey("add-component"));

        await app.RunAsync("inspector.revert-override", new JsonObject { ["component"] = "icicle.PointLight" });
        await app.SettleAsync();
        Assert.Equal(5.0, await rig.IntensityAsync("prop/lamp"));
        Assert.False(rig.Overridden("icicle.PointLight"));
        await app.DoAsync(() => app.Undo.UndoAsync());
        await app.SettleAsync();
        Assert.Equal(25.0, await rig.IntensityAsync("prop/lamp"));
        Assert.True(rig.Overridden("icicle.PointLight"));

        await app.RunAsync("inspector.revert-all-overrides");
        await app.SettleAsync();
        Assert.Equal(5.0, await rig.IntensityAsync("prop/lamp"));

        // The instance itself shows that something in it differs, and writes that to the Scene.
        await rig.ShineAsync("prop/lamp", 30);
        await rig.SelectAsync("prop");
        Assert.True(rig.Overridden("icicle.SceneInstance"));
        Assert.NotNull(app.Tree.FindKey("scene-overrides-actions"));
        await app.RunAsync("inspector.apply-overrides-to-source");
        await app.SettleAsync();
        Assert.Contains("intensity = 30", app.Text(Lamp), StringComparison.Ordinal);
        Assert.False(rig.Overridden("icicle.SceneInstance"));
        Assert.Equal(30.0, await rig.IntensityAsync("prop/lamp"));
    }

    [Fact]
    public async Task APartWithoutASceneIdAndAPartInPlayAreReadOnly()
    {
        await using var rig = await Rig.StartAsync();
        var app = rig.App;
        await rig.PlaceAsync("prop");
        await rig.PlaceAsync("prop", app: app.Game);
        // The parts of an instance that has no Scene Id have none either.
        await app.Main.CallAsync("world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "spawn",
                ["components"] = new JsonObject { ["icicle.SceneInstance"] = new JsonObject { ["scene"] = $"icicle.scene:{Lamp}" } },
            }),
        });
        string? Unnamed() => app.Main.LastIndex!.Order.Where(e => app.Main.LastIndex.SceneIdOf(e) is null && app.Main.LastIndex.ComponentsOf(e).Contains("icicle.PointLight"))
            .Select(app.Main.LastIndex.IdOf).SingleOrDefault();
        await app.UntilAsync(() => Unnamed() is not null);

        await rig.SelectAsync(Unnamed()!);
        Assert.True(rig.IntensityIsReadOnly);
        await rig.SelectAsync("prop/lamp");
        Assert.False(rig.IntensityIsReadOnly);

        await app.PlayAsync();
        await rig.SelectAsync("prop/lamp");
        Assert.True(rig.IntensityIsReadOnly);
    }

    [Fact]
    public async Task APartOfASubSceneIsReadOnly()
    {
        await using var rig = await Rig.StartAsync();
        await SpawnZoneAsync(rig);
        await rig.App.UntilAsync(() => rig.App.Main.LastIndex!.EntityOf("zone/lamp") is not null);

        await rig.SelectAsync("zone/lamp");
        Assert.True(rig.IntensityIsReadOnly);
        Assert.Null(rig.App.Tree.FindKey("add-component"));
        Assert.False((await rig.App.TryAsync("inspector.revert-override")).Ok);
    }

    [Fact]
    public async Task APartOfASubSceneIsReadOnlyOnceTheHierarchyIsKnown()
    {
        await using var rig = await Rig.StartAsync();
        var hierarchy = new TaskCompletionSource();
        rig.App.Hold = ("world.hierarchy", hierarchy.Task);
        await SpawnZoneAsync(rig);
        await rig.App.UntilAsync(() => rig.App.World().FindBySceneId("zone/lamp") is not null);
        await rig.SelectAsync("zone/lamp");
        Assert.False(rig.IntensityIsReadOnly);

        rig.App.Hold = null;
        hierarchy.SetResult();
        await rig.App.SettleAsync();
        Assert.True(rig.IntensityIsReadOnly);
    }

    private static Task SpawnZoneAsync(Rig rig) => rig.App.SpawnAsync("zone", new JsonObject
    {
        ["icicle.Transform"] = new JsonObject(),
        ["icicle.SubScene"] = new JsonObject { ["scene"] = $"icicle.scene:{Lamp}", ["pin"] = true },
    });

    [Fact]
    public async Task OfSeveralSelectedOnlyThePartsOfInstancesAreRevertedAndWritten()
    {
        await using var rig = await Rig.StartAsync();
        var app = rig.App;
        await rig.PlaceAsync("prop");
        await app.SpawnAsync("box", Light(7));
        await rig.ShineAsync("prop/lamp", 25);
        await rig.SelectAsync("prop/lamp", "box", "prop");
        var light = new JsonObject { ["component"] = "icicle.PointLight" };
        string[] To(string method) => [.. app.Sent(method).Select(static p => p["entity"]!.GetValue<string>())];

        await app.RunAsync("inspector.revert-override", light);
        Assert.Equal(["prop/lamp"], To("scene.instance_revert_override"));
        Assert.Equal(7.0, await rig.IntensityAsync("box"));
        Assert.True(app.Undo.CanUndo);

        // What was written before a refusal has to show, so the Inspector reads again.
        await rig.ShineAsync("prop/lamp", 25);
        app.Refused = "scene.instance_revert_override";
        app.Calls.Clear();
        Assert.False((await app.TryAsync("inspector.revert-override", light)).Ok);
        await app.SettleAsync();
        Assert.NotEmpty(app.Sent("scene.instance_revert_override"));
        Assert.NotEmpty(app.Sent("world.get_components"));
        app.Refused = null;

        await app.RunAsync("inspector.apply-overrides-to-source", light);
        Assert.Equal(["prop/lamp"], To("scene.instance_apply_to_source"));
        Assert.Contains("intensity = 25", app.Text(Lamp), StringComparison.Ordinal);
        Assert.False(app.Undo.CanUndo, "Undo entries of what the Scene now holds are no longer valid.");
    }

    /// <summary>Files below <c>torn/</c> that something else spoils as soon as they are written.</summary>
    private sealed class TornFiles(MemoryAssetSource inner) : IAssetSource
    {
        public string Id => inner.Id;
        public string Prefix => inner.Prefix;
        public bool CanWrite => true;
        public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default) => inner.ReadAsync(relativePath, cancellationToken);
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings) => inner.GetIds(authoredEndings);

        public Task WriteAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            inner.SetText(relativePath, "not = [a scene");
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("locked/lamp.scene", true)]
    [InlineData("torn/lamp.scene", false)]
    public async Task AFailedWriteToTheSceneKeepsUndoUnlessTheFileWasWritten(string scene, bool kept)
    {
        var files = new Dictionary<string, string> { ["lamp.scene"] = $"id = \"a800000001\"\n{LampText}" };
        IAssetSource source = kept
            ? MemoryAssetSource.FromText("test.locked", files, "locked/", isBaked: true)
            : new TornFiles(MemoryAssetSource.FromText("test.torn", files, "torn/"));
        await using var rig = await Rig.StartAsync(null, new PluginDefinition("test.source", register: [source]));
        var app = rig.App;
        await rig.PlaceAsync("prop", scene);
        await rig.ShineAsync("prop/lamp", 25);
        await rig.SelectAsync("prop/lamp");
        await app.RunAsync("inspector.revert-override", new JsonObject { ["component"] = "icicle.PointLight" });
        await rig.ShineAsync("prop/lamp", 25);
        Assert.True(app.Undo.CanUndo);

        var refused = await app.TryAsync("inspector.apply-overrides-to-source", new JsonObject { ["component"] = "icicle.PointLight" });
        Assert.False(refused.Ok);
        Assert.Equal(kept, app.Undo.CanUndo);
    }

    [Fact]
    public async Task WhatWasReadOfTheSceneIsDroppedWhenPlayStartsMeanwhile()
    {
        await using var rig = await Rig.StartAsync();
        var app = rig.App;
        await rig.PlaceAsync("prop");
        await rig.PlaceAsync("prop", app: app.Game);
        await rig.ShineAsync("prop/lamp", 25);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Hold = ("scene.instance_overrides", held.Task);
        await rig.SelectAsync("prop/lamp");
        await app.PlayAsync();
        app.Hold = null;
        held.SetResult();
        for (var i = 0; i < 20; i++)
        {
            await app.FrameAsync();
            Assert.False(rig.Card("icicle.PointLight") is not null && rig.Overridden("icicle.PointLight"));
        }

        Assert.True(rig.IntensityIsReadOnly);
    }

    [Fact]
    public async Task LogicInspectorStepsTheGraphWithoutWritingToTheAsset()
    {
        const string path = "Assets/Door.logic";
        await using var rig = await Rig.StartAsync(new() { [path] = TomlCodec.Emit(LogicGraph.ScoringGate(2).ToJson()) });
        var app = rig.App;
        rig.Asset = path;
        await app.UntilAsync(() => app.Tree.FindKey("logic-step") is not null);
        Assert.Equal("open · At Least", Shown(rig.In(MessageCatalog.EnUs), $"{path}/gate"));
        Assert.Equal("open · 不小于", Shown(rig.In(MessageCatalog.ZhCn), $"{path}/gate"));

        foreach (var (key, score) in new[] { ("logic-step", "1"), ("logic-step", "1"), ("logic-step", "2"), ("logic-reset", "0") })
        {
            app.Click(key);
            await app.FrameAsync();
            Assert.Contains(score, app.Tree.FindKey("logic-state")!.Node.Text!.PlainText);
        }
        Assert.Empty(app.Sent("asset.write"));
    }

    private const string Wood = "assets/wood.material";
    private const string WoodText = """
        id = "m111111111"
        shadingModel = "icicle.pbr@2"

        [params]
        baseColorFactor = [1.0, 0.5, 0.25, 1.0]
        metallicFactor = 0.75

        """;

    [Fact]
    public async Task ChangingAMaterialsShadingModelKeepsItsOtherParamsAndUndoBringsBackAll()
    {
        await using var rig = await Rig.StartAsync(new() { [Wood] = WoodText });
        var app = rig.App;
        var assets = app.World().GetObjectResource(AssetStore.Resource)!;
        string? Drawn() => assets.Lookup($"icicle.material:{Wood}") is { } handle ? assets.GetData<MaterialData>(handle)?.ShadingModel : null;
        void ClickInRow(string key) => app.Click(rig.InRow($"{Wood}/shadingModel", key)!.Id);
        var before = TomlParser.Parse(app.Text(Wood)).ToJsonString();

        rig.Asset = Wood;
        await app.UntilAsync(() => app.Tree.FindKey($"{Wood}/shadingModel") is not null);
        ClickInRow("select");
        await app.FrameAsync();
        ClickInRow($"icicle.unlit@{BuiltInShadingModels.Unlit.Version}");
        await app.UntilAsync(() => Drawn() == "icicle.unlit" && app.Undo.CanUndo);
        var unlit = TomlParser.Parse(app.Text(Wood));
        Assert.Equal("m111111111", unlit["id"]!.GetValue<string>());
        Assert.Equal("[1,0.5,0.25,1]", unlit["params"]!["baseColorFactor"]!.ToJsonString());

        await app.DoAsync(() => app.Undo.UndoAsync());
        await app.UntilAsync(() => Drawn() == "icicle.pbr");
        Assert.Equal(before, TomlParser.Parse(app.Text(Wood)).ToJsonString());
    }

    /// <summary>The open color popover of the light <c>lamp</c> or of <see cref="Wood"/>, which both begin with <see cref="Orange"/>.</summary>
    private sealed class ColorRig(Rig rig, bool file) : IAsyncDisposable
    {
        private static readonly UiColor Orange = Shown([1.0, 0.5, 0.25]);
        private readonly string _row = file ? $"{Wood}/params/baseColorFactor" : "icicle.PointLight/color";

        public RealAppRig App => rig.App;
        public bool Open => rig.InRow(_row, "picker") is not null;

        public static async Task<ColorRig> StartAsync(bool file = false)
        {
            var colors = new ColorRig(await Rig.StartAsync(new() { [Wood] = WoodText }), file);
            await colors.App.SpawnAsync("lamp", new() { ["icicle.PointLight"] = new JsonObject { ["color"] = new JsonArray(1.0, 0.5, 0.25) } });
            await colors.App.SpawnAsync("other", Light(5.0));
            await colors.LookAsync(file ? Wood : null, "lamp");
            await colors.OpenAsync();
            return colors;
        }

        public Task LookAsync(string? asset, string entity)
        {
            rig.Asset = asset;
            return rig.SelectAsync(entity);
        }

        public Task OpenAsync()
        {
            App.Click(rig.InRow(_row, "swatch")!.Id);
            return App.SettleAsync();
        }

        public LaidOutUiNode Track(string channel) => rig.InRow($"{_row}.{channel}", "track")!;
        public LaidOutUiNode Rail(string channel) => rig.InRow($"{_row}.{channel}", "track/rail")!;
        public LaidOutUiNode Popover => rig.InRow(_row, "picker")!;

        /// <summary>Chooses the middle of a slider: 0.5 for L, 0.2 for C.</summary>
        public Task ChooseMiddleAsync(string channel)
        {
            App.Click(Track(channel).Id);
            return App.SettleAsync();
        }

        public async Task TypeAsync(string channel, string number)
        {
            App.Click(Box(channel).Id);
            await App.SettleAsync();
            App.Type(number);
            await App.SettleAsync();
        }

        /// <summary>Presses in the middle of a node and moves by each of <paramref name="moves"/>, without letting go.</summary>
        public async Task DragAsync(LaidOutUiNode node, params double[] moves)
        {
            var (x, y) = (node.X + node.Width / 2.0, node.Y + node.Height / 2.0);
            App.Pointer(PointerPhase.Down, x, y);
            foreach (var dx in moves)
            {
                App.Pointer(PointerPhase.Move, x += dx, y, dx);
                await App.SettleAsync();
            }
        }

        public Task LetGoAsync()
        {
            App.Pointer(PointerPhase.Up, App.Surface!.State.PointerX, App.Surface.State.PointerY);
            return App.SettleAsync();
        }

        public LaidOutUiNode Box(string channel) => rig.InRow($"{_row}.{channel}", $"{_row}.{channel}.num")!;

        /// <summary>The light, or the file, holds the first color but for these channels, and there are <paramref name="steps"/> undo steps.</summary>
        public async Task HoldsAsync(int steps, double? l = null, double? c = null, double? a = null)
        {
            var now = file
                ? TomlParser.Parse(App.Text(Wood))["params"]!["baseColorFactor"]!
                : (await App.ComponentAsync("lamp", "icicle.PointLight"))!["color"]!;
            var first = ColorMath.ToOklch(Orange);
            var expected = (l, c, a) == (null, null, null) ? Orange : ColorMath.FromOklch(l ?? first.L, c ?? first.C, first.H, a ?? 1.0);
            Assert.Equal(
                (ColorMath.ColorText(expected), steps),
                (ColorMath.ColorText(Shown([.. now.AsArray().Select(static v => v!.GetValue<double>())])), App.Undo.Depth));
        }

        // Both hold linear light, and a light no alpha.
        private static UiColor Shown(double[] held)
        {
            double Encoded(int i) => held[i] <= 0.0031308 ? 12.92 * held[i] : 1.055 * Math.Pow(held[i], 1.0 / 2.4) - 0.055;
            return new UiColor(Encoded(0), Encoded(1), Encoded(2), held.Length > 3 ? held[3] : 1.0);
        }

        public ValueTask DisposeAsync() => rig.DisposeAsync();
    }

    [Fact]
    public async Task WhatIsChosenInAColorPopoverIsOneUndoStepAndEscapeTakesAllOfItBack()
    {
        await using var colors = await ColorRig.StartAsync();
        var app = colors.App;
        Assert.InRange(colors.Popover.Width, 200, 300);
        var (track, rail) = (colors.Track("l"), colors.Rail("l"));
        Assert.Equal((track.X, track.Width, track.Y + track.Height / 2.0), (rail.X, rail.Width, rail.Y + rail.Height / 2.0));

        await colors.ChooseMiddleAsync("l");
        await colors.ChooseMiddleAsync("c");
        await colors.HoldsAsync(0, l: 0.5, c: 0.2);
        app.Key("Escape");
        await app.SettleAsync();
        Assert.False(colors.Open);
        await colors.HoldsAsync(0);

        await colors.OpenAsync();
        await colors.ChooseMiddleAsync("l");
        await colors.ChooseMiddleAsync("c");
        app.Click("elsewhere");
        await app.SettleAsync();
        Assert.False(colors.Open);
        await colors.HoldsAsync(1, l: 0.5, c: 0.2);
        await app.DoAsync(() => app.Undo.UndoAsync());
        await colors.HoldsAsync(0);
    }

    [Theory]
    [InlineData(false, "a press outside")]
    [InlineData(false, "a window without focus")]
    [InlineData(false, "another selection")]
    [InlineData(true, "a press outside")]
    [InlineData(true, "Tab")]
    [InlineData(true, "a window without focus")]
    [InlineData(true, "another selection")]
    public async Task ANumberTypedInAColorPopoverIsWrittenHoweverThePopoverCloses(bool file, string by)
    {
        await using var colors = await ColorRig.StartAsync(file);
        var app = colors.App;
        await colors.ChooseMiddleAsync("l");
        // A light has no alpha, and only the last box is left by Tab.
        await colors.TypeAsync(file ? "a" : "c", file ? "0.5" : "0.1");

        if (by == "Tab") app.Key("Tab");
        else if (by == "a press outside") app.Click("elsewhere");
        else if (by == "another selection") await colors.LookAsync(null, "other");
        else app.Dispatch(new FocusInputEvent("main", Focused: false));
        await app.SettleAsync();

        Assert.False(colors.Open);
        await colors.HoldsAsync(1, l: 0.5, c: file ? null : 0.1, a: file ? 0.5 : null);
        await app.DoAsync(() => app.Undo.UndoAsync());
        await colors.HoldsAsync(0);
    }

    [Fact]
    public async Task ASliderOfAColorHeldWhileTheWindowLosesTheFocusKeepsWhatItChose()
    {
        await using var colors = await ColorRig.StartAsync();
        await colors.DragAsync(colors.Track("l"), 0.0);
        colors.App.Dispatch(new FocusInputEvent("main", Focused: false));
        await colors.App.SettleAsync();
        Assert.False(colors.Open);
        await colors.HoldsAsync(1, l: 0.5);
        await colors.App.DoAsync(() => colors.App.Undo.UndoAsync());
        await colors.HoldsAsync(0);
    }

    [Fact]
    public async Task TheNumberOfAColorChannelFollowsThePointer()
    {
        await using var colors = await ColorRig.StartAsync();
        await colors.ChooseMiddleAsync("l");
        // The range of L is 120 pixels of the pointer.
        await colors.DragAsync(colors.Box("l"), 6.0, 6.0, 6.0, 6.0, -12.0);
        await colors.HoldsAsync(0, l: 0.6);
        await colors.LetGoAsync();
        await colors.HoldsAsync(0, l: 0.6);
    }

    [Fact]
    public async Task AColorKeepsItsHueAndChromaWhileItsLightnessPassesBlackAndWhite()
    {
        await using var colors = await ColorRig.StartAsync();
        var track = colors.Track("l");
        await colors.DragAsync(track, -track.Width, 2.0 * track.Width, -track.Width);
        await colors.LetGoAsync();
        await colors.HoldsAsync(0, l: 0.5);
    }

    [Fact]
    public async Task EscapeWhileASliderOfAColorIsHeldTakesBackThatSliderOnly()
    {
        await using var colors = await ColorRig.StartAsync();
        await colors.ChooseMiddleAsync("l");
        await colors.DragAsync(colors.Track("c"), 30.0);
        colors.App.Key("Escape");
        await colors.App.SettleAsync();
        Assert.True(colors.Open);
        await colors.HoldsAsync(0, l: 0.5);
        colors.App.Key("Escape");
        await colors.App.SettleAsync();
        Assert.False(colors.Open);
        await colors.HoldsAsync(0);
    }

    [Fact]
    public async Task AnOpenMaterialFollowsAnEditFromOutsideAndANewFileAppears()
    {
        const string stone = "assets/stone.material";
        await using var rig = await Rig.StartAsync(new() { [Wood] = WoodText });
        var app = rig.App;
        bool Shows(string metallic) => app.Tree.PaintList.Any(n =>
            n.Id.Contains($"/{Wood}/params/metallicFactor/", StringComparison.Ordinal) && n.Node.Text?.PlainText.Contains(metallic, StringComparison.Ordinal) == true);
        rig.Asset = Wood;
        await app.UntilAsync(() => Shows("0.75"));

        app.Files.SetText(Wood, app.Text(Wood).Replace("0.75", "0.25", StringComparison.Ordinal));
        app.Files.SetText(stone, "shadingModel = \"icicle.pbr@2\"\n");
        app.Files.NotifyChanged(Wood, stone);

        await app.UntilAsync(() => Shows("0.25") && app.Assets.IdOf(stone) is not null);
    }
}
