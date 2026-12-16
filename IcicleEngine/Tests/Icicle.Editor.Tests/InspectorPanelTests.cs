using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Editor.Palette;
using Icicle.Editor.Selection;
using Icicle.UI;
using Xunit;

namespace Icicle.Editor.Tests;

public sealed class InspectorPanelTests
{
    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    [InlineData((byte)4)]
    public void PngDecoderDecodesAllFiveScanlineFiltersAndReadsHeader(byte filter)
    {
        var pixels = new byte[]
        {
            10, 20, 30, 255, 40, 80, 120, 200,
            70, 90, 110, 180, 200, 150, 50, 255,
        };
        var bytes = CorePanelTestHarness.EncodeRgbaPng(2, 2, pixels, filter);

        Assert.True(PngDecoder.TryReadInfo(bytes, out var info));
        Assert.Equal(2, info.Width);
        Assert.Equal(2, info.Height);
        Assert.Equal(8, info.BitDepth);
        Assert.Equal(6, info.ColorType);
        Assert.Equal(4, info.Channels);

        var decoded = PngDecoder.DecodeRgba(Convert.ToBase64String(bytes));
        Assert.Equal(2, decoded.Width);
        Assert.Equal(2, decoded.Height);
        Assert.Equal(pixels, decoded.Data);
    }

    [Fact]
    public void PngDecoderRejectsInvalidSignature()
    {
        Assert.False(PngDecoder.TryReadInfo([1, 2, 3, 4], out _));
        Assert.Throws<InvalidDataException>(() => PngDecoder.DecodeRgba([1, 2, 3, 4]));
    }

    [Fact]
    public void InspectorSchemaHumanizesParsesShapesRoundTripsEulerAndMergesMultiValues()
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

        // Euler <-> quaternion round-trip
        var euler = new[] { 15.0, -30.0, 45.0 };
        var q = InspectorSchema.QuaternionOf(euler);
        var back = InspectorSchema.EulerOf(q);
        for (var i = 0; i < 3; i++)
            Assert.InRange(Math.Abs(back[i] - euler[i]), 0.0, 1e-3);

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

    [Fact]
    public void MaterialFilesWithShadingModelPreservesCompatibleParamsAndDropsInvalidEnums()
    {
        Assert.True(MaterialFiles.IsMaterialFile("assets/wood.material"));
        Assert.False(MaterialFiles.IsMaterialFile("assets/hero.glb#mat0"));
        Assert.False(MaterialFiles.IsMaterialFile("assets/wood.png"));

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
    public async Task InspectorPanelMultiSelectLockCommandsMaterialAndPngPreviewPassMemoBoundaries()
    {
        var entityComps = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["e1"] = new JsonObject
            {
                ["icicle.Transform"] = new JsonObject
                {
                    ["translation"] = new JsonArray(1, 2, 3),
                    ["rotation"] = new JsonArray(0, 0, 0, 1),
                    ["scale"] = new JsonArray(1, 1, 1),
                },
                ["icicle.PointLight"] = new JsonObject { ["intensity"] = 10.0 },
            },
            ["e2"] = new JsonObject
            {
                ["icicle.Transform"] = new JsonObject
                {
                    ["translation"] = new JsonArray(1, 5, 3),
                    ["rotation"] = new JsonArray(0, 0, 0, 1),
                    ["scale"] = new JsonArray(1, 1, 1),
                },
                ["icicle.PointLight"] = new JsonObject { ["intensity"] = 20.0 },
            },
        };
        string? clipboard = null;
        var samplePngB64 = Convert.ToBase64String(CorePanelTestHarness.EncodeRgbaPng(4, 2, new byte[4 * 2 * 4]));

        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            switch (method)
            {
                case "asset.kinds":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetKindsResponse());
                case "asset.importers":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                case "asset.file_changes":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() });
                case "asset.list":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.AssetListResponse(["assets/wood.material", "assets/tex.png"]));
                case "asset.read":
                {
                    var path = p!["path"]!.GetValue<string>();
                    if (path.EndsWith(".material", StringComparison.Ordinal))
                    {
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["json"] = new JsonObject
                            {
                                ["shadingModel"] = "icicle.pbr",
                                ["params"] = new JsonObject { ["roughness"] = 0.4 },
                            },
                            ["version"] = "v1",
                        });
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["base64"] = samplePngB64 });
                }
                case "render.shading_models":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["models"] = new JsonArray(new JsonObject
                        {
                            ["id"] = "icicle.pbr",
                            ["schema"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["params"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["roughness"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                                        },
                                    },
                                },
                            },
                        }),
                    });
                case "registry.schema":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = new JsonObject
                        {
                            ["icicle.Transform"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["translation"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 3, ["maxItems"] = 3 },
                                },
                            },
                            ["icicle.PointLight"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["intensity"] = new JsonObject { ["type"] = "number", ["default"] = 1.0 },
                                },
                            },
                            ["icicle.Camera"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject(),
                            },
                        },
                        ["resources"] = new JsonObject(),
                    });
                case "world.get_resources":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["resources"] = new JsonObject() });
                case "world.get_components":
                {
                    var key = p!["entity"]!.GetValueKind() == System.Text.Json.JsonValueKind.String
                        ? p["entity"]!.GetValue<string>()
                        : $"#{p["entity"]!.GetValue<ulong>()}";
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = entityComps.TryGetValue(key, out var c) ? c.DeepClone() : new JsonObject(),
                    });
                }
                case "scene.copy_components":
                {
                    var ent = p!["entity"]!.GetValue<string>();
                    var comp = p["components"]!.AsArray()[0]!.GetValue<string>();
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["text"] = entityComps[ent][comp]!.ToJsonString(),
                    });
                }
                case "scene.paste_components":
                {
                    var comp = p!["components"]!.AsArray()[0]!.GetValue<string>();
                    var text = p["text"]!.GetValue<string>();
                    var inverse = new JsonArray();
                    foreach (var en in p["entities"]!.AsArray())
                    {
                        var key = en!.GetValue<string>();
                        inverse.Add((JsonNode?)new JsonObject
                        {
                            ["op"] = "insert",
                            ["entity"] = key,
                            ["components"] = new JsonObject { [comp] = entityComps[key][comp]!.DeepClone() },
                            ["restore"] = true,
                        });
                        entityComps[key][comp] = JsonNode.Parse(text);
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["inverse"] = inverse });
                }
                case "world.apply":
                {
                    foreach (var n in p!["ops"]!.AsArray())
                    {
                        var op = n!.AsObject();
                        var kind = op["op"]!.GetValue<string>();
                        var ent = op["entity"]!.GetValue<string>();
                        if (!entityComps.TryGetValue(ent, out var map)) continue;
                        if (kind is "insert" or "mutate")
                        {
                            if (op["components"] is JsonObject bag)
                            {
                                foreach (var (k, v) in bag)
                                {
                                    // Empty insert resets component to defaults
                                    if (kind == "insert" && k == "icicle.PointLight" && v is JsonObject vo && vo.Count == 0)
                                        map[k] = new JsonObject { ["intensity"] = 1.0 };
                                    else
                                        map[k] = v?.DeepClone();
                                }
                            }
                        }
                        else if (kind == "remove" && op["components"] is JsonArray remArr)
                        {
                            foreach (var rc in remArr) map.Remove(rc!.GetValue<string>());
                        }
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["inverse"] = new JsonArray() });
                }
                case "host.set_clipboard":
                    clipboard = p?["text"]?.GetValue<string>();
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "host.get_clipboard":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["text"] = clipboard });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        string? selectedAsset = null;
        var now = 0.0;
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => now));
        var cat = new AssetCatalogue(main);
        await cat.PullAsync();

        UiSurface? surface = null;
        var fields = new EditorFields(new FieldsOptions(() => { }, () => surface));
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main,
            Assets: cat,
            World: () => main,
            Selection: () => sel.Current,
            Asset: () => selectedAsset,
            Fields: fields,
            Menus: new CorePanelTestHarness.StubMenuController(),
            Surface: () => surface,
            Rebuild: () => { },
            Now: () => now,
            Preferences: new CorePanelTestHarness.MemoryPreferences(),
            SceneName: _ => "main.scene"));

        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Inspector);
        surface = surf;

        // 1. Empty selection builds scene header cleanly across 2 frames
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);

        // 2. Multi-selection inspects shared components with mixed values
        sel.Set(["e1", "e2"], "e1");
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);

        // 3. Add / copy / paste / reset / remove component commands
        Assert.True((await registry.RunAsync("inspector.add-component", new JsonObject { ["component"] = "icicle.Camera" }, CommandSource.Protocol)).Ok);
        Assert.True(entityComps["e1"].ContainsKey("icicle.Camera"));
        await panel.RefreshAsync();
        Assert.True((await registry.RunAsync("inspector.remove-component", new JsonObject { ["component"] = "icicle.Camera" }, CommandSource.Protocol)).Ok);
        Assert.False(entityComps["e1"].ContainsKey("icicle.Camera"));

        sel.Set(["e1"], "e1");
        await panel.RefreshAsync();
        Assert.True((await registry.RunAsync("inspector.copy-component", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol)).Ok);

        sel.Set(["e2"], "e2");
        await panel.RefreshAsync();
        var beforePaste = main.Undo.Position;
        Assert.True((await registry.RunAsync("inspector.paste-component-values", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol)).Ok);
        Assert.Equal(10.0, entityComps["e2"]["icicle.PointLight"]!["intensity"]!.GetValue<double>());
        // The paste is an undo step: the Undo Position moves (so the Scene reads dirty) and undo restores the old value.
        Assert.NotEqual(beforePaste, main.Undo.Position);
        Assert.NotNull(await main.Undo.UndoAsync());
        Assert.Equal(20.0, entityComps["e2"]["icicle.PointLight"]!["intensity"]!.GetValue<double>());
        Assert.Equal(beforePaste, main.Undo.Position);
        Assert.True((await registry.RunAsync("inspector.paste-component-values", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol)).Ok);

        await panel.RefreshAsync();
        Assert.True((await registry.RunAsync("inspector.reset-component", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol)).Ok);
        Assert.Equal(1.0, entityComps["e2"]["icicle.PointLight"]!["intensity"]!.GetValue<double>());

        // 4. Lock / unlock
        Assert.False(panel.IsLocked);
        Assert.True((await registry.RunAsync("inspector.toggle-lock", null, CommandSource.Protocol)).Ok);
        Assert.True(panel.IsLocked);
        Assert.True((await registry.RunAsync("inspector.toggle-lock", new JsonObject { ["locked"] = false }, CommandSource.Protocol)).Ok);
        Assert.False(panel.IsLocked);

        // 5. Material & PNG asset inspection builds cleanly under BuildBoundary
        sel.Clear();
        selectedAsset = "assets/wood.material";
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);

        selectedAsset = "assets/tex.png";
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);
    }

    [Fact]
    public async Task InspectorFrameWithAnUnchangedLargeSelectionDoesNotAllocatePerSelectedId()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main,
            Assets: new AssetCatalogue(main),
            World: () => main,
            Selection: () => sel.Current,
            Asset: () => null,
            Fields: new EditorFields(new FieldsOptions(() => { }, () => null)),
            Menus: new CorePanelTestHarness.StubMenuController(),
            Surface: () => null,
            Rebuild: () => { },
            Now: () => 0.0,
            Preferences: new CorePanelTestHarness.MemoryPreferences(),
            SceneName: _ => "main.scene"));

        sel.Set(Enumerable.Range(0, 10_000).Select(static i => $"#{i}"), "#0");
        await panel.RefreshAsync();
        for (var i = 0; i < 3; i++) panel.Frame(default);

        var allocated = Allocations.Measure(() =>
        {
            for (var i = 0; i < 100; i++) panel.Frame(default);
        });

        Assert.True(allocated < 64 * 1024, $"100 frames allocated {allocated} bytes");
    }

    [Fact]
    public void EulerCacheStaysBoundedAtMaxCapacityWithLruEviction()
    {
        InspectorPanel.ClearEulerCache();
        var cap = InspectorPanel.MaxEulerCacheEntries;
        Assert.Equal(512, cap);

        var firstQuat = InspectorSchema.QuaternionOf([10.0, 20.0, 30.0]);
        InspectorPanel.SetCachedEuler(firstQuat, [10.0, 20.0, 30.0]);

        var secondQuat = InspectorSchema.QuaternionOf([11.0, 20.0, 30.0]);
        InspectorPanel.SetCachedEuler(secondQuat, [11.0, 20.0, 30.0]);

        for (var i = 2; i < cap; i++)
        {
            var e = new[] { 1.0 + i * 0.13, 2.0 + i * 0.07, 3.0 + i * 0.03 };
            InspectorPanel.SetCachedEuler(InspectorSchema.QuaternionOf(e), e);
        }
        Assert.Equal(cap, InspectorPanel.EulerCacheCount);

        // Promote firstQuat to MRU so secondQuat becomes LRU.
        Assert.True(InspectorPanel.TryGetCachedEuler(firstQuat, out var hit));
        Assert.Equal([10.0, 20.0, 30.0], hit);

        // Insert 100 more unique rotations; size must remain capped at 512.
        for (var i = 0; i < 100; i++)
        {
            var e = new[] { 0.25 * (i + 1), 45.5, 90.25 };
            InspectorPanel.SetCachedEuler(InspectorSchema.QuaternionOf(e), e);
        }
        Assert.Equal(cap, InspectorPanel.EulerCacheCount);
        Assert.True(InspectorPanel.TryGetCachedEuler(firstQuat, out _));
        Assert.False(InspectorPanel.TryGetCachedEuler(secondQuat, out _));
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

    private sealed class CapturingServices(
        ISelectionStore selection,
        Func<string, string, JsonObject?, Task<JsonNode?>> call) : IEditorServices
    {
        public List<Func<MessageCatalog, string>> StatusReceipts { get; } = [];
        public object? LastQuickPickSpec { get; private set; }
        public ISelectionStore Selection => selection;
        public string World => "default";
        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            call(appId, method, parameters);
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec)
        {
            LastQuickPickSpec = spec;
            return Task.FromResult((false, default(T)));
        }
        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);
        public void Status(Func<MessageCatalog, string> receipt) => StatusReceipts.Add(receipt);
        public void Toast(EditorToast toast) { }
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

    [Fact]
    public async Task InspectorPanelLocalizesBuiltInsPreservesCustomVerbatimAddsTooltipsAndLocalizesQuickPickStatusAndUndo()
    {
        var entityComps = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["e1"] = new JsonObject
            {
                ["icicle.PointLight"] = new JsonObject { ["intensity"] = 10.0, ["range"] = 12.0 },
                ["game.CustomComp"] = new JsonObject { ["myCustomProp"] = 42.0 },
            },
        };

        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            switch (method)
            {
                case "asset.kinds":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetKindsResponse());
                case "asset.importers":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                case "asset.file_changes":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() });
                case "asset.list":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.AssetListResponse(["assets/wood.material"]));
                case "asset.read":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["json"] = new JsonObject
                        {
                            ["shadingModel"] = "icicle.pbr@2",
                            ["params"] = new JsonObject
                            {
                                ["baseColorFactor"] = new JsonArray(1, 1, 1, 1),
                                ["roughnessFactor"] = 0.4,
                            },
                            ["renderState"] = new JsonObject
                            {
                                ["alphaMode"] = "opaque",
                                ["doubleSided"] = false,
                            },
                        },
                        ["version"] = "v1",
                    });
                case "render.shading_models":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["models"] = new JsonArray(new JsonObject
                        {
                            ["id"] = "icicle.pbr@2",
                            ["schema"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["params"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["baseColorFactor"] = new JsonObject
                                            {
                                                ["type"] = "array",
                                                ["items"] = new JsonObject { ["type"] = "number" },
                                                ["minItems"] = 4,
                                                ["maxItems"] = 4,
                                                ["description"] = "Linear RGBA.",
                                                ["x-icicle"] = new JsonObject { ["color"] = new JsonObject { ["space"] = "linear" } },
                                            },
                                            ["roughnessFactor"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                                        },
                                    },
                                    ["renderState"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["alphaMode"] = new JsonObject { ["enum"] = new JsonArray("opaque", "mask"), ["default"] = "opaque" },
                                            ["doubleSided"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
                                        },
                                    },
                                },
                            },
                        }),
                    });
                case "registry.schema":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = new JsonObject
                        {
                            ["icicle.PointLight"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["intensity"] = new JsonObject { ["type"] = "number", ["default"] = 1.0 },
                                    ["range"] = new JsonObject { ["type"] = "number", ["default"] = 10.0, ["description"] = "Light attenuation radius." },
                                },
                            },
                            ["icicle.Camera"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject(),
                            },
                            ["game.CustomComp"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["myCustomProp"] = new JsonObject { ["type"] = "number", ["default"] = 0.0, ["description"] = "Custom game value." },
                                },
                            },
                            ["game.OtherComp"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject(),
                            },
                        },
                        ["resources"] = new JsonObject
                        {
                            ["icicle.GlobalIllumination"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["x-icicle"] = new JsonObject { ["state"] = true, ["object"] = false },
                                ["properties"] = new JsonObject
                                {
                                    ["relocationEnabled"] = new JsonObject { ["type"] = "boolean", ["default"] = true, ["description"] = "Moves probes out of geometry." },
                                    ["debugProbeRadius"] = new JsonObject { ["type"] = "number", ["default"] = 0.15 },
                                },
                            },
                        },
                    });
                case "world.get_resources":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["resources"] = new JsonObject
                        {
                            ["icicle.GlobalIllumination"] = new JsonObject
                            {
                                ["relocationEnabled"] = true,
                                ["debugProbeRadius"] = 0.15,
                            },
                        },
                    });
                case "world.get_components":
                {
                    var key = p!["entity"]!.GetValueKind() == System.Text.Json.JsonValueKind.String
                        ? p["entity"]!.GetValue<string>()
                        : $"#{p["entity"]!.GetValue<ulong>()}";
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = entityComps.TryGetValue(key, out var c) ? c.DeepClone() : new JsonObject(),
                    });
                }
                case "scene.copy_components":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["text"] = "{}" });
                case "world.apply":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["inverse"] = new JsonArray(new JsonObject { ["op"] = "mutate", ["entity"] = "e1" }),
                    });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        string? selectedAsset = null;
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var cat = new AssetCatalogue(main);
        await cat.PullAsync();

        var fields = new EditorFields(new FieldsOptions(() => { }, () => null));
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main,
            Assets: cat,
            World: () => main,
            Selection: () => sel.Current,
            Asset: () => selectedAsset,
            Fields: fields,
            Menus: new CorePanelTestHarness.StubMenuController(),
            Surface: () => null,
            Rebuild: () => { },
            Now: () => 0.0,
            Preferences: new CorePanelTestHarness.MemoryPreferences(),
            SceneName: _ => "main.scene"));

        var services = new CapturingServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        var tokens = CorePanelTestHarness.DefaultTokens();
        BuildContext Ctx(MessageCatalog m) => new(tokens, m, id => new UiTooltip(id));

        // 1. Scene Resource localization (icicle.GlobalIllumination) in zh-CN, en-US, and en-XA.
        await panel.RefreshAsync();
        var zhScene = panel.Build(Ctx(MessageCatalog.ZhCn));
        var giCard = FindNodeByKey(zhScene, "card-icicle.GlobalIllumination")!;
        var giTitle = FindNodeByKey(giCard, "title")!;
        Assert.Equal("全局光照", giTitle.Text!.PlainText);
        Assert.False(giTitle.Text.Verbatim);

        var relocRow = FindNodeByKey(giCard, "icicle.GlobalIllumination/relocationEnabled")!;
        var relocLabel = FindNodeByKey(relocRow, "label")!;
        var relocText = FindNodeByKey(relocLabel, "text")!;
        Assert.Equal("探针重定位", relocText.Text!.PlainText);
        Assert.False(relocText.Text.Verbatim);
        Assert.NotNull(relocLabel.Tooltip);
        Assert.Equal("探针重定位", relocLabel.Tooltip!.Title);
        Assert.Equal("Moves probes out of geometry.", relocLabel.Tooltip.Description);
        Assert.Equal(["relocationEnabled"], relocLabel.Tooltip.Data);

        var probeRow = FindNodeByKey(giCard, "icicle.GlobalIllumination/debugProbeRadius")!;
        Assert.Equal("调试探针半径", FindNodeByKey(probeRow, "text")!.Text!.PlainText);

        var enScene = panel.Build(Ctx(MessageCatalog.EnUs));
        Assert.Equal("Global Illumination", FindNodeByKey(FindNodeByKey(enScene, "card-icicle.GlobalIllumination")!, "title")!.Text!.PlainText);
        Assert.Equal("Probe Relocation", FindNodeByKey(FindNodeByKey(enScene, "icicle.GlobalIllumination/relocationEnabled")!, "text")!.Text!.PlainText);

        var xaScene = panel.Build(Ctx(MessageCatalog.EnXa));
        var xaTitle = FindNodeByKey(FindNodeByKey(xaScene, "card-icicle.GlobalIllumination")!, "title")!;
        Assert.StartsWith("［", xaTitle.Text!.PlainText);
        Assert.False(xaTitle.Text.Verbatim);

        // 2. Entity with built-in Component + Custom game Component.
        sel.Set(["e1"], "e1");
        await panel.RefreshAsync();
        var zhEntity = panel.Build(Ctx(MessageCatalog.ZhCn));

        var plCard = FindNodeByKey(zhEntity, "card-icicle.PointLight")!;
        var plTitle = FindNodeByKey(plCard, "title")!;
        Assert.Equal("点光源", plTitle.Text!.PlainText);
        Assert.False(plTitle.Text.Verbatim);

        var rangeRow = FindNodeByKey(plCard, "icicle.PointLight/range")!;
        var rangeLabel = FindNodeByKey(rangeRow, "label")!;
        Assert.Equal("照射范围", FindNodeByKey(rangeLabel, "text")!.Text!.PlainText);
        Assert.False(FindNodeByKey(rangeLabel, "text")!.Text!.Verbatim);
        Assert.Equal("照射范围", rangeLabel.Tooltip!.Title);
        Assert.Equal("Light attenuation radius.", rangeLabel.Tooltip.Description);
        Assert.Equal(["range"], rangeLabel.Tooltip.Data);

        var customCard = FindNodeByKey(zhEntity, "card-game.CustomComp")!;
        var customTitle = FindNodeByKey(customCard, "title")!;
        Assert.Equal("Custom Comp", customTitle.Text!.PlainText);
        Assert.True(customTitle.Text.Verbatim);

        var customRow = FindNodeByKey(customCard, "game.CustomComp/myCustomProp")!;
        var customLabel = FindNodeByKey(customRow, "label")!;
        var customText = FindNodeByKey(customLabel, "text")!;
        Assert.Equal("My Custom Prop", customText.Text!.PlainText);
        Assert.True(customText.Text.Verbatim);
        Assert.Equal("My Custom Prop", customLabel.Tooltip!.Title);
        Assert.Equal("Custom game value.", customLabel.Tooltip.Description);
        Assert.Equal(["myCustomProp"], customLabel.Tooltip.Data);

        // 3. inspector.add-component QuickPick has localized labels, raw IDs in Keys, and is searchable by both.
        await registry.RunAsync("inspector.add-component", null, CommandSource.Button, interactive: true);
        var pickSpec = Assert.IsType<QuickPickSpec<JsonObject>>(services.LastQuickPickSpec);
        var camItem = pickSpec.Items.Single(i => i.Id == "icicle.Camera");
        Assert.Equal("相机", camItem.Label(MessageCatalog.ZhCn));
        Assert.Equal("Camera", camItem.Label(MessageCatalog.EnUs));
        Assert.Equal("icicle.Camera", camItem.Keys!(MessageCatalog.ZhCn));
        var otherItem = pickSpec.Items.Single(i => i.Id == "game.OtherComp");
        Assert.Equal("Other Comp", otherItem.Label(MessageCatalog.ZhCn));
        Assert.Equal("game.OtherComp", otherItem.Keys!(MessageCatalog.ZhCn));

        var palette = new CommandPalette(new StubPaletteHost(registry));
        _ = palette.QuickPickAsync(pickSpec);
        var palNode = palette.Node(Ctx(MessageCatalog.ZhCn))!;
        var inputField = FindNodeByKey(palNode, "field")!;
        inputField.TextInput!.OnChange!("icicle.Camera");
        palette.Node(Ctx(MessageCatalog.ZhCn));
        Assert.Equal("icicle.Camera", palette.Highlight);

        inputField.TextInput.OnChange!("相机");
        palette.Node(Ctx(MessageCatalog.ZhCn));
        Assert.Equal("icicle.Camera", palette.Highlight);
        palette.Dismiss();

        // 4. inspector.copy-component status receipt & field edit undo label localize dynamically.
        Assert.True((await registry.RunAsync("inspector.copy-component", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol)).Ok);
        var receipt = services.StatusReceipts.Last();
        Assert.Equal("已复制 点光源", receipt(MessageCatalog.ZhCn));
        Assert.Equal("Copied Point Light", receipt(MessageCatalog.EnUs));

        // Trigger an interactive field edit (ArrowUp step) so EditJsonAsync opens its own localized UndoGroup.
        var rangeCell = rangeRow.Children![1];
        rangeCell.OnKeyDown!(new UiKeyEvent("r", "ArrowUp", "ArrowUp", InputModifier.None, false, "Up", () => { }));
        await Task.Delay(50);
        Assert.NotNull(main.Undo.UndoLabel);
        Assert.Equal("更改 照射范围", main.Undo.UndoLabel!(MessageCatalog.ZhCn));
        Assert.Equal("Change Range", main.Undo.UndoLabel(MessageCatalog.EnUs));

        // 5. Material params & renderState group localize in zh-CN.
        sel.Clear();
        selectedAsset = "assets/wood.material";
        panel.Frame(default);
        await Task.Delay(50);
        panel.Frame(default);
        var zhMat = panel.Build(Ctx(MessageCatalog.ZhCn));
        var baseColorRow = FindNodeByKey(zhMat, "assets/wood.material/params/baseColorFactor")!;
        Assert.Equal("基础颜色", FindNodeByKey(baseColorRow, "text")!.Text!.PlainText);
        Assert.False(FindNodeByKey(baseColorRow, "text")!.Text!.Verbatim);
        Assert.Equal(["baseColorFactor"], FindNodeByKey(baseColorRow, "label")!.Tooltip!.Data);

        var roughRow = FindNodeByKey(zhMat, "assets/wood.material/params/roughnessFactor")!;
        Assert.Equal("粗糙度", FindNodeByKey(roughRow, "text")!.Text!.PlainText);

        var rsGroup = FindNodeByKey(zhMat, "assets/wood.material/renderState")!;
        var rsHead = FindNodeByKey(rsGroup, "head")!;
        Assert.Equal("渲染状态", FindNodeByKey(rsHead, "label")!.Text!.PlainText);
        Assert.False(FindNodeByKey(rsHead, "label")!.Text!.Verbatim);
        Assert.Equal(["renderState"], rsHead.Tooltip!.Data);

        // Expand renderState group and verify its children localize too.
        rsHead.OnClick!(new UiPointerEvent("h", "h", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
        var zhMatOpen = panel.Build(Ctx(MessageCatalog.ZhCn));
        var alphaRow = FindNodeByKey(zhMatOpen, "assets/wood.material/renderState/alphaMode")!;
        Assert.Equal("透明模式", FindNodeByKey(alphaRow, "text")!.Text!.PlainText);
        Assert.False(FindNodeByKey(alphaRow, "text")!.Text!.Verbatim);
    }

    [Fact]
    public async Task InspectorPanelResponsiveLabelWidthAdaptsAcrossResizesWithoutBuildBoundaryStaleness()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, _) => method switch
        {
            "registry.schema" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["components"] = new JsonObject(),
                ["resources"] = new JsonObject
                {
                    ["icicle.GlobalIllumination"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["x-icicle"] = new JsonObject { ["state"] = true, ["object"] = false },
                        ["properties"] = new JsonObject
                        {
                            ["debugProbeRadius"] = new JsonObject { ["type"] = "number", ["default"] = 0.15 },
                        },
                    },
                },
            }),
            "world.get_resources" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["resources"] = new JsonObject
                {
                    ["icicle.GlobalIllumination"] = new JsonObject { ["debugProbeRadius"] = 0.15 },
                },
            }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var fields = new EditorFields(new FieldsOptions(
            () => { },
            () => null,
            LabelPercent: 38.0,
            MinLabelWidth: 108.0,
            MaxLabelWidth: 168.0));
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main,
            Assets: new AssetCatalogue(main),
            World: () => main,
            Selection: () => sel.Current,
            Asset: () => null,
            Fields: fields,
            Menus: new CorePanelTestHarness.StubMenuController(),
            Surface: () => null,
            Rebuild: () => { },
            Now: () => 0.0,
            SceneName: _ => "main.scene"));
        await panel.RefreshAsync();

        var tokens = CorePanelTestHarness.DefaultTokens();
        var msg = MessageCatalog.ZhCn;
        var tree = new UiTree(
            ui =>
            {
                var ctx = new BuildContext(tokens, msg, id => new UiTooltip(id), ui);
                var body = ui.Memo("panel:inspector", [tokens, msg, panel.Version], () => panel.Build(ctx));
                return new UiNode
                {
                    Key = "root",
                    Style = new UiStyle { Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100), FlexDirection = FlexDirection.Column },
                    Children = [body],
                };
            },
            width: 240,
            height: 400);
        tree.CheckBoundaries = true;

        double MeasureAt(double width)
        {
            tree.Width = width;
            tree.Invalidate();
            tree.Build();
            tree.Layout();
            return tree.FindKey("label")!.Width;
        }

        // Width changes must adapt label width purely at layout time without tripping CheckBoundaries.
        Assert.Equal(108.0, MeasureAt(240.0), 1);
        Assert.Equal(136.8, MeasureAt(360.0), 1);
        Assert.Equal(168.0, MeasureAt(520.0), 1);
    }

    [Fact]
    public async Task InspectorPanelSceneOverridesUnlockDerivedHighlightCardsAndDispatchRevertAndApplyRpcs()
    {
        var hasPointLightOverride = true;
        var rpcCalls = new List<(string Method, JsonObject Params)>();
        var entityComps = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["prop"] = new JsonObject
            {
                ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(0, 0, 0) },
                ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/lamp.scene" },
            },
            ["prop/lamp"] = new JsonObject
            {
                ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(0, 1, 0) },
                ["icicle.PointLight"] = new JsonObject { ["intensity"] = 25.0 },
            },
            ["#5"] = new JsonObject
            {
                ["icicle.PointLight"] = new JsonObject { ["intensity"] = 5.0 },
            },
        };

        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            rpcCalls.Add((method, p is not null ? (JsonObject)p.DeepClone() : new JsonObject()));
            switch (method)
            {
                case "world.hierarchy":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["entities"] = new JsonArray(
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 1,
                                ["parent"] = null,
                                ["sceneId"] = "prop",
                                ["sceneInstance"] = true,
                                ["components"] = hasPointLightOverride
                                    ? new JsonArray("icicle.SceneInstance", "icicle.SceneOverrides", "icicle.Transform")
                                    : new JsonArray("icicle.SceneInstance", "icicle.Transform"),
                            },
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 2,
                                ["parent"] = 1,
                                ["sceneId"] = "prop/lamp",
                                ["sceneInstance"] = false,
                                ["components"] = new JsonArray("icicle.PointLight", "icicle.Transform"),
                            },
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 5,
                                ["parent"] = 1,
                                ["sceneInstance"] = false,
                                ["components"] = new JsonArray("icicle.PointLight"),
                            }),
                    });
                case "registry.schema":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = new JsonObject
                        {
                            ["icicle.Transform"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["translation"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 3, ["maxItems"] = 3 },
                                },
                            },
                            ["icicle.PointLight"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["intensity"] = new JsonObject { ["type"] = "number", ["default"] = 1.0 },
                                },
                            },
                            ["icicle.SceneInstance"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["scene"] = new JsonObject { ["type"] = "string", ["x-icicle"] = new JsonObject { ["asset"] = "icicle.scene" } },
                                },
                            },
                        },
                        ["resources"] = new JsonObject(),
                    });
                case "world.get_components":
                {
                    var key = p!["entity"]!.GetValueKind() == System.Text.Json.JsonValueKind.String
                        ? p["entity"]!.GetValue<string>()
                        : $"#{p["entity"]!.GetValue<ulong>()}";
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = entityComps.TryGetValue(key, out var c) ? c.DeepClone() : new JsonObject(),
                    });
                }
                case "scene.instance_overrides":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["instance"] = "1",
                        ["sceneId"] = "prop",
                        ["scene"] = "icicle.scene:assets/lamp.scene",
                        ["hasOverrides"] = hasPointLightOverride,
                        ["overrides"] = hasPointLightOverride
                            ? new JsonObject
                            {
                                ["entities"] = new JsonObject
                                {
                                    ["lamp"] = new JsonObject
                                    {
                                        ["set"] = new JsonObject
                                        {
                                            ["icicle.PointLight"] = new JsonObject { ["intensity"] = 25.0 },
                                        },
                                    },
                                },
                            }
                            : new JsonObject(),
                        ["staleTargets"] = new JsonArray(),
                    });
                case "scene.instance_revert_override":
                    hasPointLightOverride = false;
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["instance"] = "1",
                        ["reverted"] = true,
                        ["hasOverrides"] = false,
                        ["inverse"] = new JsonArray(
                            (JsonNode)new JsonObject
                            {
                                ["op"] = "insert",
                                ["entity"] = "prop/lamp",
                                ["components"] = new JsonObject { ["icicle.PointLight"] = new JsonObject { ["intensity"] = 25.0 } },
                            }),
                    });
                case "scene.instance_apply_to_source":
                    hasPointLightOverride = false;
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["instance"] = "1",
                        ["path"] = "assets/lamp.scene",
                        ["applied"] = true,
                        ["hasOverrides"] = false,
                    });
                case "world.apply":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["inverse"] = new JsonArray() });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var currentWorld = main;
        await main.IndexAsync();
        await game.IndexAsync();

        var cat = new AssetCatalogue(main);
        UiSurface? surface = null;
        var fields = new EditorFields(new FieldsOptions(() => { }, () => surface));
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main,
            Assets: cat,
            World: () => currentWorld,
            Selection: () => sel.Current,
            Asset: () => null,
            Fields: fields,
            Menus: new CorePanelTestHarness.StubMenuController(),
            Surface: () => surface,
            Rebuild: () => { },
            Now: () => 0.0,
            SceneName: _ => "main.scene"));

        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => currentWorld.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => currentWorld.Undo);
        panel.Register(registry);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Inspector);
        surface = surf;

        // 1. Derived entity with stable SceneId in Edit Mode: unlocked & overridden PointLight card highlighted.
        sel.Set(["prop/lamp"], "prop/lamp");
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);

        var plCard = tree.FindKey("card-icicle.PointLight")!;
        Assert.NotNull(plCard);
        var plHead = FindNodeByKey(plCard.Node, "head")!;
        Assert.NotNull(plHead.Style!.Border);

        var trCard = tree.FindKey("card-icicle.Transform")!;
        var trHead = FindNodeByKey(trCard.Node, "head")!;
        Assert.Null(trHead.Style!.Border);

        var intensityRow = FindNodeByKey(plCard.Node, "icicle.PointLight/intensity")!;
        var intensityInput = intensityRow.Children![1];
        Assert.False(intensityInput.States?.Disabled == true);
        Assert.NotNull(tree.FindKey("add-component"));

        // 2. Revert Override dispatches scene.instance_revert_override scoped to entity + component and records undo.
        var beforeUndo = main.Undo.Position;
        var revOne = await registry.RunAsync("inspector.revert-override", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol);
        Assert.True(revOne.Ok, revOne.Message);
        Assert.Contains(rpcCalls, c =>
            c.Method == "scene.instance_revert_override" &&
            c.Params["entity"]?.GetValue<string>() == "prop/lamp" &&
            c.Params["component"]?.GetValue<string>() == "icicle.PointLight");
        Assert.NotEqual(beforeUndo, main.Undo.Position);

        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Null(FindNodeByKey(tree.FindKey("card-icicle.PointLight")!.Node, "head")!.Style!.Border);

        // 3. Re-enable override and verify Scene Instance root highlights + Revert All + Apply to Source RPCs.
        hasPointLightOverride = true;
        sel.Set(["prop"], "prop");
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.NotNull(FindNodeByKey(tree.FindKey("card-icicle.SceneInstance")!.Node, "head")!.Style!.Border);
        Assert.NotNull(tree.FindKey("scene-overrides-actions"));

        var applyRes = await registry.RunAsync("inspector.apply-overrides-to-source", null, CommandSource.Protocol);
        Assert.True(applyRes.Ok, applyRes.Message);
        Assert.Contains(rpcCalls, c =>
            c.Method == "scene.instance_apply_to_source" &&
            c.Params["entity"]?.GetValue<string>() == "prop");

        hasPointLightOverride = true;
        sel.Set(["prop/lamp"], "prop/lamp");
        await panel.RefreshAsync();
        var revAllRes = await registry.RunAsync("inspector.revert-all-overrides", null, CommandSource.Protocol);
        Assert.True(revAllRes.Ok, revAllRes.Message);
        Assert.Contains(rpcCalls, c =>
            c.Method == "scene.instance_revert_override" &&
            c.Params["entity"]?.GetValue<string>() == "prop" &&
            !c.Params.ContainsKey("component") &&
            !c.Params.ContainsKey("target"));

        // 4. Unnamed derived entity (#5) stays read-only.
        sel.Set(["#5"], "#5");
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);
        var unnamedPl = FindNodeByKey(tree.FindKey("card-icicle.PointLight")!.Node, "icicle.PointLight/intensity")!;
        Assert.True(unnamedPl.Children![1].States?.Disabled == true);

        // 5. Derived entity in Play Mode stays read-only.
        currentWorld = game;
        sel.Set(["prop/lamp"], "prop/lamp");
        panel.Frame(default);
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);
        var playPl = FindNodeByKey(tree.FindKey("card-icicle.PointLight")!.Node, "icicle.PointLight/intensity")!;
        Assert.True(playPl.Children![1].States?.Disabled == true);
    }

    [Fact]
    public async Task InspectorPanelLastIndexUpdateBumpsVersionAndSubSceneDerivedChildrenStayReadOnly()
    {
        var includeHierarchy = false;
        var entityComps = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["zone"] = new JsonObject
            {
                ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(0, 0, 0) },
                ["icicle.SubScene"] = new JsonObject { ["scene"] = "icicle.scene:assets/zone.scene" },
            },
            ["zone/crate"] = new JsonObject
            {
                ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(1, 2, 3) },
                ["icicle.PointLight"] = new JsonObject { ["intensity"] = 8.0 },
            },
        };

        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            switch (method)
            {
                case "world.hierarchy":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["entities"] = includeHierarchy
                            ? new JsonArray(
                                (JsonNode)new JsonObject
                                {
                                    ["entity"] = 10,
                                    ["parent"] = null,
                                    ["sceneId"] = "zone",
                                    ["sceneInstance"] = true,
                                    ["components"] = new JsonArray("icicle.SubScene", "icicle.Transform"),
                                },
                                (JsonNode)new JsonObject
                                {
                                    ["entity"] = 11,
                                    ["parent"] = 10,
                                    ["sceneId"] = "zone/crate",
                                    ["sceneInstance"] = false,
                                    ["components"] = new JsonArray("icicle.PointLight", "icicle.Transform"),
                                })
                            : new JsonArray(
                                (JsonNode)new JsonObject
                                {
                                    ["entity"] = 11,
                                    ["parent"] = null,
                                    ["sceneId"] = "zone/crate",
                                    ["sceneInstance"] = false,
                                    ["components"] = new JsonArray("icicle.PointLight", "icicle.Transform"),
                                }),
                    });
                case "registry.schema":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = new JsonObject
                        {
                            ["icicle.Transform"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["translation"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 3, ["maxItems"] = 3 },
                                },
                            },
                            ["icicle.PointLight"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["intensity"] = new JsonObject { ["type"] = "number", ["default"] = 1.0 },
                                },
                            },
                            ["icicle.SubScene"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["scene"] = new JsonObject { ["type"] = "string", ["x-icicle"] = new JsonObject { ["asset"] = "icicle.scene" } },
                                },
                            },
                        },
                        ["resources"] = new JsonObject(),
                    });
                case "world.get_components":
                {
                    var key = p!["entity"]!.GetValueKind() == System.Text.Json.JsonValueKind.String
                        ? p["entity"]!.GetValue<string>()
                        : $"#{p["entity"]!.GetValue<ulong>()}";
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = entityComps.TryGetValue(key, out var c) ? c.DeepClone() : new JsonObject(),
                    });
                }
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var cat = new AssetCatalogue(main);
        UiSurface? surface = null;
        var fields = new EditorFields(new FieldsOptions(() => { }, () => surface));
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main,
            Assets: cat,
            World: () => main,
            Selection: () => sel.Current,
            Asset: () => null,
            Fields: fields,
            Menus: new CorePanelTestHarness.StubMenuController(),
            Surface: () => surface,
            Rebuild: () => { },
            Now: () => 0.0,
            SceneName: _ => "main.scene"));

        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Inspector);
        surface = surf;

        // 1. Initial build BEFORE hierarchy includes SubScene parent (zone/crate appears top-level).
        sel.Set(["zone/crate"], "zone/crate");
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);
        var versionBeforeIndexUpdate = panel.Version;

        // 2. Hierarchy updates asynchronously so zone/crate is now a derived child of icicle.SubScene "zone".
        // The next frame must bump Version, so building the memoized tree WITHOUT calling RefreshAsync first NEVER throws BuildBoundary staleness!
        includeHierarchy = true;
        main.Cache.Forget();
        await main.IndexAsync();
        panel.Frame(default);
        Assert.True(panel.Version > versionBeforeIndexUpdate, "A frame after World().LastIndex changed must bump InspectorPanel.Version.");
        CorePanelTestHarness.BuildTwoFrames(tree);

        // 3. Derived child of icicle.SubScene must stay READ-ONLY even in Edit Mode with a stable SceneId!
        var plCard = tree.FindKey("card-icicle.PointLight")!;
        Assert.NotNull(plCard);
        var intensityRow = FindNodeByKey(plCard.Node, "icicle.PointLight/intensity")!;
        Assert.True(intensityRow.Children![1].States?.Disabled == true, "SubScene derived child fields must be disabled (read-only).");
        Assert.Null(tree.FindKey("add-component"));
        Assert.False((await registry.RunAsync("inspector.revert-override", null, CommandSource.Protocol)).Ok);
    }

    [Fact]
    public async Task InspectorPanelMixedMultiSelectFiltersRevertAndApplyAndClearsUndoAfterApplyToSource()
    {
        var rpcCalls = new List<(string Method, JsonObject Params)>();
        var failNextRevert = false;
        IcicleError? failNextApply = null;
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            if (p is not null)
                rpcCalls.Add((method, (JsonObject)p.DeepClone()));
            switch (method)
            {
                case "asset.kinds":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetKindsResponse());
                case "asset.importers":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                case "asset.file_changes":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() });
                case "asset.list":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.AssetListResponse(["assets/prop.scene"]));
                case "registry.schema":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = new JsonObject
                        {
                            ["icicle.SceneInstance"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject { ["scene"] = new JsonObject { ["type"] = "string" } },
                            },
                            ["icicle.PointLight"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject { ["intensity"] = new JsonObject { ["type"] = "number" } },
                            },
                        },
                        ["resources"] = new JsonObject(),
                    });
                case "world.hierarchy":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["entities"] = new JsonArray(
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 1,
                                ["parent"] = null,
                                ["sceneId"] = "prop",
                                ["sceneInstance"] = true,
                                ["components"] = new JsonArray("icicle.SceneId", "icicle.SceneInstance", "icicle.SceneOverrides", "icicle.PointLight"),
                            },
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 2,
                                ["sceneId"] = "prop/lamp",
                                ["parent"] = 1,
                                ["sceneInstance"] = false,
                                ["components"] = new JsonArray("icicle.SceneId", "icicle.ChildOf", "icicle.PointLight"),
                            },
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 3,
                                ["parent"] = null,
                                ["sceneId"] = "box",
                                ["sceneInstance"] = false,
                                ["components"] = new JsonArray("icicle.SceneId", "icicle.PointLight"),
                            }),
                    });
                case "world.get_components":
                {
                    var eid = p!["entity"]!.GetValue<string>();
                    if (eid == "prop")
                    {
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["components"] = new JsonObject
                            {
                                ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/prop.scene" },
                                ["icicle.PointLight"] = new JsonObject { ["intensity"] = 1.0 },
                            },
                        });
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = new JsonObject
                        {
                            ["icicle.PointLight"] = new JsonObject { ["intensity"] = 5.0 },
                        },
                    });
                }
                case "scene.instance_overrides":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["hasOverrides"] = true,
                        ["overrides"] = new JsonObject
                        {
                            ["entities"] = new JsonObject
                            {
                                ["lamp"] = new JsonObject
                                {
                                    ["set"] = new JsonObject
                                    {
                                        ["icicle.PointLight"] = new JsonObject { ["intensity"] = 5.0 },
                                    },
                                },
                            },
                        },
                        ["staleTargets"] = new JsonArray(),
                    });
                case "scene.instance_revert_override":
                {
                    if (failNextRevert)
                    {
                        failNextRevert = false;
                        throw new IcicleError("icicle.invalid", "simulated partial failure");
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["inverse"] = new JsonArray(new JsonObject { ["op"] = "insert", ["entity"] = "prop/lamp", ["component"] = "icicle.PointLight" }),
                    });
                }
                case "scene.instance_apply_to_source":
                    if (failNextApply is { } applyError)
                    {
                        failNextApply = null;
                        throw applyError;
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["applied"] = true });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        await main.IndexAsync();

        var cat = new AssetCatalogue(main);
        UiSurface? surface = null;
        var fields = new EditorFields(new FieldsOptions(() => { }, () => surface));
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main,
            Assets: cat,
            World: () => main,
            Selection: () => sel.Current,
            Asset: () => null,
            Fields: fields,
            Menus: new CorePanelTestHarness.StubMenuController(),
            Surface: () => surface,
            Rebuild: () => { },
            Now: () => 0.0));

        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Inspector);
        surface = surf;

        // Multi-select derived child ("prop/lamp") + normal entity ("box") + instance root ("prop").
        sel.Set(["prop/lamp", "box", "prop"], "prop/lamp");
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);

        // 1. Component-level revert-override must ONLY call RPC on editable derived child "prop/lamp".
        rpcCalls.Clear();
        var revRes = await registry.RunAsync("inspector.revert-override", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol);
        Assert.True(revRes.Ok, revRes.Message);
        var revertEntities = rpcCalls
            .Where(c => c.Method == "scene.instance_revert_override")
            .Select(c => c.Params["entity"]?.GetValue<string>() ?? string.Empty)
            .ToArray();
        Assert.Equal(["prop/lamp"], revertEntities);
        Assert.True(main.Undo.CanUndo);

        // 2. Partial RPC failure inside revert-override must still mark panel stale so RefreshAsync reloads!
        await panel.RefreshAsync();
        rpcCalls.Clear();
        failNextRevert = true;
        var failedRev = await registry.RunAsync("inspector.revert-override", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol);
        Assert.False(failedRev.Ok);
        rpcCalls.Clear();
        await panel.RefreshAsync();
        Assert.Contains(rpcCalls, c => c.Method == "world.get_components");

        // 3. Component-level apply-overrides-to-source must ONLY call RPC on "prop/lamp" AND clear UndoStack!
        Assert.True(main.Undo.CanUndo);
        rpcCalls.Clear();
        var applyRes = await registry.RunAsync("inspector.apply-overrides-to-source", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol);
        Assert.True(applyRes.Ok, applyRes.Message);
        var applyEntities = rpcCalls
            .Where(c => c.Method == "scene.instance_apply_to_source")
            .Select(c => c.Params["entity"]?.GetValue<string>() ?? string.Empty)
            .ToArray();
        Assert.Equal(["prop/lamp"], applyEntities);
        Assert.False(main.Undo.CanUndo, "Apply to source must clear invalidated entity undo entries.");

        // 4. An apply that fails before it writes keeps Undo; one that wrote the file and then failed clears it.
        Assert.True((await registry.RunAsync("inspector.revert-override", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol)).Ok);
        failNextApply = new IcicleError(IcicleErrorCodes.Forbidden, "Source Scene \"assets/prop.scene\" is read-only.");
        Assert.False((await registry.RunAsync("inspector.apply-overrides-to-source", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol)).Ok);
        Assert.True(main.Undo.CanUndo);
        failNextApply = new IcicleError(
            IcicleErrorCodes.BadState,
            "Wrote assets/prop.scene, but reloading icicle.scene:assets/prop.scene failed: unreadable; its applied overrides are now in the file.",
            new JsonObject { ["file"] = "assets/prop.scene", ["written"] = true });
        Assert.False((await registry.RunAsync("inspector.apply-overrides-to-source", new JsonObject { ["component"] = "icicle.PointLight" }, CommandSource.Protocol)).Ok);
        Assert.False(main.Undo.CanUndo, "An apply that wrote the source must clear Undo even when its reload failed.");
    }

    [Fact]
    public async Task InspectorPanelRefreshDiscardsStaleOverridesWhenWorldSwitchesMidFetch()
    {
        var overridesStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOverrides = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (appId, method, p) =>
        {
            switch (method)
            {
                case "asset.kinds":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetKindsResponse());
                case "asset.importers":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                case "asset.file_changes":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() });
                case "asset.list":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.AssetListResponse(["assets/prop.scene"]));
                case "registry.schema":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = new JsonObject
                        {
                            ["icicle.SceneInstance"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject { ["scene"] = new JsonObject { ["type"] = "string" } },
                            },
                            ["icicle.PointLight"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject { ["intensity"] = new JsonObject { ["type"] = "number" } },
                            },
                        },
                        ["resources"] = new JsonObject(),
                    });
                case "world.hierarchy":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["entities"] = new JsonArray(
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 1,
                                ["parent"] = null,
                                ["sceneId"] = "prop",
                                ["sceneInstance"] = true,
                                ["components"] = new JsonArray("icicle.SceneId", "icicle.SceneInstance"),
                            },
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 2,
                                ["sceneId"] = "prop/lamp",
                                ["parent"] = 1,
                                ["sceneInstance"] = false,
                                ["components"] = new JsonArray("icicle.SceneId", "icicle.ChildOf", "icicle.PointLight"),
                            }),
                    });
                case "world.get_components":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = new JsonObject
                        {
                            ["icicle.PointLight"] = new JsonObject { ["intensity"] = appId == "play" ? 99.0 : 5.0 },
                        },
                    });
                case "scene.instance_overrides":
                    if (appId == "main")
                    {
                        overridesStarted.TrySetResult();
                        return releaseOverrides.Task;
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["hasOverrides"] = false,
                        ["overrides"] = new JsonObject(),
                        ["staleTargets"] = new JsonArray(),
                    });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var currentWorld = main;
        await main.IndexAsync();
        await game.IndexAsync();

        var cat = new AssetCatalogue(main);
        UiSurface? surface = null;
        var fields = new EditorFields(new FieldsOptions(() => { }, () => surface));
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main,
            Assets: cat,
            World: () => currentWorld,
            Selection: () => sel.Current,
            Asset: () => null,
            Fields: fields,
            Menus: new CorePanelTestHarness.StubMenuController(),
            Surface: () => surface,
            Rebuild: () => { },
            Now: () => 0.0));

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Inspector);
        surface = surf;

        sel.Set(["prop/lamp"], "prop/lamp");
        var staleRefresh = panel.RefreshAsync();
        await overridesStarted.Task;

        // Switch from Edit world (main) to Play world (game) while main's FetchOverridesAsync is in flight.
        currentWorld = game;

        // Release main's stale overrides claiming PointLight is overridden.
        releaseOverrides.SetResult(new JsonObject
        {
            ["hasOverrides"] = true,
            ["overrides"] = new JsonObject
            {
                ["entities"] = new JsonObject
                {
                    ["lamp"] = new JsonObject
                    {
                        ["set"] = new JsonObject
                        {
                            ["icicle.PointLight"] = new JsonObject { ["intensity"] = 5.0 },
                        },
                    },
                },
            },
            ["staleTargets"] = new JsonArray(),
        });
        await staleRefresh;

        // Build BEFORE refreshing game: stale main overrides must NOT have been applied!
        CorePanelTestHarness.BuildTwoFrames(tree);
        var plCard = tree.FindKey("card-icicle.PointLight");
        if (plCard is not null)
            Assert.Null(FindNodeByKey(plCard.Node, "head")!.Style!.Border);

        // And because _stale was preserved and _seenIndex wasn't clobbered, RefreshAsync now loads game's state cleanly.
        await panel.RefreshAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.NotNull(tree.FindKey("card-icicle.PointLight"));
        Assert.Null(FindNodeByKey(tree.FindKey("card-icicle.PointLight")!.Node, "head")!.Style!.Border);
    }

    [Fact]
    public async Task LogicInspectorStepsTheGraphWithoutWritingToTheAsset()
    {
        const string path = "Assets/Door.logic";
        var rpc = new CorePanelTestHarness.RecordingRpc();
        int writes = 0;
        rpc.Handler = (_, method, _) =>
        {
            if (method == "asset.write") writes++;
            return Task.FromResult<JsonNode?>(method == "asset.read"
                ? new JsonObject { ["json"] = LogicGraph.ScoringGate(2).ToJson() } : new JsonObject());
        };
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        UiSurface? surface = null;
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main, Assets: new AssetCatalogue(main), World: () => main,
            Selection: () => sel.Current, Asset: () => path,
            Fields: new EditorFields(new FieldsOptions(() => { }, () => surface)),
            Menus: new CorePanelTestHarness.StubMenuController(), Surface: () => surface,
            Rebuild: () => { }, Now: () => 0.0));
        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Inspector);
        surface = surf;
        panel.Frame(default);
        var deadline = Environment.TickCount64 + 2000;
        do
        {
            CorePanelTestHarness.BuildTwoFrames(tree);
            if (tree.FindKey("logic-step") is not null) break;
            await Task.Delay(10);
        } while (Environment.TickCount64 < deadline);
        string Read() => tree.FindKey("logic-state")!.Node.Text!.PlainText;
        void Click(string key)
        {
            var n = tree.FindKey(key);
            Assert.NotNull(n);
            n.Node.OnClick!(new UiPointerEvent(key, key, null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
            CorePanelTestHarness.BuildTwoFrames(tree);
        }
        Click("logic-step");
        Assert.Contains("1", Read());
        Click("logic-step");
        Assert.Contains("1", Read());
        Click("logic-step");
        Assert.Contains("2", Read());
        Click("logic-reset");
        Assert.Contains("0", Read());
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task InspectorPanelDisplaysEnvMapThumbnailPreviewForHdrAssets()
    {
        var samplePngB64 = Convert.ToBase64String(CorePanelTestHarness.EncodeRgbaPng(4, 2, new byte[4 * 2 * 4]));
        var thumbnailRefs = new List<string>();
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            switch (method)
            {
                case "asset.kinds":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["kinds"] = new JsonArray(
                            new JsonObject { ["id"] = "icicle.envMap", ["extensions"] = new JsonArray(".hdr", ".exr") }),
                    });
                case "asset.importers":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                case "asset.file_changes":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() });
                case "asset.list":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["assets"] = new JsonArray(new JsonObject
                        {
                            ["path"] = "assets/sky.hdr",
                            ["kind"] = "icicle.envMap",
                            ["ref"] = "icicle.envMap:assets/sky.hdr",
                        }),
                    });
                case "asset.load":
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "render.thumbnail":
                    if (p?["ref"]?.GetValue<string>() is { } r)
                        thumbnailRefs.Add(r);
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["preview"] = new JsonObject { ["base64"] = samplePngB64 },
                        ["pixelHash"] = "env123",
                    });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var cat = new AssetCatalogue(main);
        await cat.PullAsync();

        UiSurface? surface = null;
        var fields = new EditorFields(new FieldsOptions(() => { }, () => surface));
        var panel = new InspectorPanel(new InspectorPanelOptions(
            Main: main,
            Assets: cat,
            World: () => main,
            Selection: () => sel.Current,
            Asset: () => "assets/sky.hdr",
            Fields: fields,
            Menus: new CorePanelTestHarness.StubMenuController(),
            Surface: () => surface,
            Rebuild: () => { },
            Now: () => 0.0));

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Inspector);
        surface = surf;

        // First build triggers thumbnail request; wait briefly for async thumbnail decode then rebuild.
        CorePanelTestHarness.BuildTwoFrames(tree);
        var deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline && tree.FindKey("texture-preview") is null)
        {
            await Task.Delay(10);
            CorePanelTestHarness.BuildTwoFrames(tree);
        }

        Assert.Contains("icicle.envMap:assets/sky.hdr", thumbnailRefs);
        Assert.NotNull(tree.FindKey("texture-preview"));
        var sizeNode = tree.FindKey("texture-size");
        Assert.NotNull(sizeNode);
        Assert.Equal("4 × 2", sizeNode!.Node.Text!.PlainText);
    }
}
