using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Fields;
using Icicle.Editor.Inspector;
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
                    var key = p!["entity"]!.GetValue<string>();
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
        for (var i = 0; i < 3; i++) panel.Frame();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) panel.Frame();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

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
}
