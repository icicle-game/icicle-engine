using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.UI;
using Xunit;

namespace Icicle.Editor.Tests;

public sealed class HierarchyPanelTests
{
    private static EntityIndex BuildSampleIndex()
    {
        // Tree:
        //   1 (root) [icicle.Transform]
        //     2 (child-a) [icicle.Transform, icicle.Camera]
        //     3 (child-b) [icicle.Transform, icicle.PointLight]
        //   4 (prefab) [icicle.Transform, icicle.SceneInstance]
        //     5 (derived-mesh) [icicle.Transform, icicle.MeshRenderer]
        return new EntityIndex(
            order: [1, 2, 3, 4, 5],
            instances: [4],
            parent: new Dictionary<ulong, ulong> { [2] = 1, [3] = 1, [5] = 4 },
            children: new Dictionary<ulong, ImmutableArray<ulong>>
            {
                [1] = [2, 3],
                [4] = [5],
            },
            sceneIds: new Dictionary<ulong, string>
            {
                [1] = "root",
                [2] = "child-a",
                [3] = "child-b",
                [4] = "prefab",
                [5] = "derived-mesh",
            },
            entities: new Dictionary<string, ulong>(StringComparer.Ordinal)
            {
                ["root"] = 1,
                ["child-a"] = 2,
                ["child-b"] = 3,
                ["prefab"] = 4,
                ["derived-mesh"] = 5,
            },
            components: new Dictionary<ulong, ImmutableArray<string>>
            {
                [1] = ["icicle.Transform"],
                [2] = ["icicle.Transform", "icicle.Camera"],
                [3] = ["icicle.Transform", "icicle.PointLight"],
                [4] = ["icicle.Transform", "icicle.SceneInstance"],
                [5] = ["icicle.Transform", "icicle.MeshRenderer"],
            });
    }

    [Fact]
    public void HierarchyRowsBuildsFoldedTreeAndPreservesAncestorChainWhenFiltering()
    {
        var index = BuildSampleIndex();
        Assert.Equal("PointLight", HierarchyRows.ShortName("icicle.PointLight"));
        Assert.True(HierarchyRows.Matches("t:camera", "child-a", ["icicle.Camera"]));
        Assert.False(HierarchyRows.Matches("t:mesh", "child-a", ["icicle.Camera"]));

        // Collapsed root hides children
        var closed = HierarchyRows.Build(index, _ => false, string.Empty);
        Assert.Equal(["root", "prefab"], closed.Select(r => r.Key).ToArray());
        Assert.Equal(HierarchyFold.Closed, closed[0].Fold);
        Assert.True(closed[1].Instance);

        // Open prefab exposes derived child flagged Derived=true
        var opened = HierarchyRows.Build(index, id => id == "prefab", string.Empty);
        Assert.Equal(["root", "prefab", "derived-mesh"], opened.Select(r => r.Key).ToArray());
        Assert.True(opened[2].Derived);
        Assert.False(opened[1].Derived);

        // Filter keeps ancestor chain as Context=true even when folded
        var filtered = HierarchyRows.Build(index, _ => false, "t:PointLight");
        Assert.Equal(["root", "child-b"], filtered.Select(r => r.Key).ToArray());
        Assert.True(filtered[0].Context);
        Assert.False(filtered[1].Context);
    }

    [Fact]
    public void RowSetSeparatesDurableSceneIdsFromEphemeralRefsAndFollowsRenames()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var active = main;
        var set = new RowSet(main, game, () => active);

        Assert.True(set.Set("hero", true));
        Assert.True(set.Set("#42", true));
        Assert.True(set.Has("hero"));
        Assert.True(set.Has("#42"));

        // Switching to game keeps durable SceneId but isolates ephemeral #42
        active = game;
        Assert.True(set.Has("hero"));
        Assert.False(set.Has("#42"));

        // Follow in game mode leaves main's durable SceneId untouched
        var from = new EntityIndex(
            [1], [], [], [],
            new Dictionary<ulong, string> { [1] = "hero" },
            new Dictionary<string, ulong>(StringComparer.Ordinal) { ["hero"] = 1 },
            new Dictionary<ulong, ImmutableArray<string>> { [1] = [] });
        var to = new EntityIndex(
            [1], [], [], [],
            new Dictionary<ulong, string> { [1] = "player" },
            new Dictionary<string, ulong>(StringComparer.Ordinal) { ["player"] = 1 },
            new Dictionary<ulong, ImmutableArray<string>> { [1] = [] });
        Assert.True(set.Follow(from, to));
        Assert.True(set.Has("player"));
        Assert.True(set.Has("hero")); // durable entry preserved during Play

        // Follow in main mode renames durable hero -> player
        active = main;
        Assert.True(set.Follow(from, to));
        Assert.True(set.Has("player"));
        Assert.False(set.Has("hero"));

        // Main replacement drops main's ephemeral keys
        main.Forget();
        Assert.False(set.Has("#42"));
        Assert.True(set.Has("player"));
    }

    [Fact]
    public void EntityCommandsShiftedMovesContiguousAndDisjointSelections()
    {
        Assert.Equal([2UL, 1UL, 3UL], EntityCommands.Shifted([1, 2, 3], new HashSet<ulong> { 2 }, down: false));
        Assert.Equal([1UL, 3UL, 2UL], EntityCommands.Shifted([1, 2, 3], new HashSet<ulong> { 2 }, down: true));
        Assert.Equal([1UL, 2UL, 3UL], EntityCommands.Shifted([1, 2, 3], new HashSet<ulong> { 1 }, down: false));
        Assert.Equal([1UL, 2UL, 3UL], EntityCommands.Shifted([1, 2, 3], new HashSet<ulong> { 3 }, down: true));
        Assert.Equal([1UL, 2UL, 3UL, 4UL], EntityCommands.Shifted([1, 3, 2, 4], new HashSet<ulong> { 2 }, down: false));
    }

    [Fact]
    public async Task HierarchyFrameWithUnchangedLargeSelectionAndHiddenSetDoesNotAllocatePerEntity()
    {
        const int count = 2_000;
        var hiddenSends = 0;
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, _) =>
        {
            switch (method)
            {
                case "world.changes":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["structure"] = 1 });
                case "world.query":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["entities"] = new JsonArray([.. Enumerable.Range(1, count).Select(static i => (JsonNode)new JsonObject
                        {
                            ["entity"] = i,
                            ["sceneId"] = $"e{i}",
                            ["components"] = new JsonObject(),
                            ["names"] = new JsonArray("icicle.Transform"),
                        })]),
                        ["cursor"] = null,
                    });
                case "world.hierarchy":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["entities"] = new JsonArray([.. Enumerable.Range(1, count).Select(static i => (JsonNode)new JsonObject
                        {
                            ["entity"] = i,
                            ["parent"] = null,
                            ["sceneId"] = $"e{i}",
                            ["components"] = new JsonArray("icicle.Transform"),
                        })]),
                    });
                case "render.set_hidden":
                    hiddenSends++;
                    return Task.FromResult<JsonNode?>(new JsonObject());
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var panel = new HierarchyPanel(new HierarchyPanelOptions(
            Selection: sel,
            Main: main,
            Game: main,
            World: () => main,
            Surface: () => null,
            Menus: new CorePanelTestHarness.StubMenuController(),
            AddPoint: () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))),
            Rebuild: () => { },
            RequestFrame: () => { },
            Toast: _ => { },
            Store: new CorePanelTestHarness.MemoryLayoutStore()));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);
        await panel.OpenedAsync();
        await main.CurrentAsync();

        var ids = Enumerable.Range(1, count).Select(static i => $"e{i}").ToArray();
        sel.Set(ids, "e1");
        Assert.True((await registry.RunAsync("hierarchy.toggle-hidden", new JsonObject
        {
            ["entities"] = new JsonArray([.. ids.Select(static id => (JsonNode?)JsonValue.Create(id))]),
        }, CommandSource.Protocol)).Ok);
        for (var i = 0; i < 3; i++) panel.Frame(default);
        Assert.Equal(1, hiddenSends);

        var allocated = Allocations.Measure(() =>
        {
            for (var i = 0; i < 100; i++) panel.Frame(default);
        });

        Assert.True(allocated < 64 * 1024, $"100 frames allocated {allocated} bytes");
        Assert.Equal(1, hiddenSends);
    }

    [Fact]
    public async Task HierarchyPanelCommandsProtectDerivedReorderRootsLeaseRenderHidingAndCheckMemo()
    {
        var appliedOps = new List<JsonObject>();
        var entities = new List<(ulong Id, string SceneId, ulong? Parent, string[] Comps)>
        {
            (1, "alpha", null, ["icicle.Transform"]),
            (2, "beta", null, ["icicle.Transform", "icicle.Camera"]),
            (3, "prefab", null, ["icicle.Transform", "icicle.SceneInstance"]),
            (4, "derived", 3, ["icicle.Transform", "icicle.MeshRenderer"]),
        };
        var hiddenSent = new List<JsonArray>();
        ulong nextId = 10;

        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            switch (method)
            {
                case "world.changes":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["cursor"] = 1,
                        ["hierarchy"] = new JsonArray(entities.Select(e => (JsonNode?)JsonValue.Create(e.Id)).ToArray()),
                        ["structure"] = 1,
                    });
                case "world.hierarchy":
                {
                    var rows = new JsonArray();
                    foreach (var e in entities)
                    {
                        rows.Add((JsonNode)new JsonObject
                        {
                            ["entity"] = e.Id,
                            ["parent"] = e.Parent,
                            ["sceneId"] = e.SceneId,
                            ["sceneInstance"] = e.Comps.Contains("icicle.SceneInstance"),
                            ["components"] = new JsonArray(e.Comps.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
                        });
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["entities"] = rows });
                }
                case "world.get_components":
                {
                    var key = p!["entity"]!;
                    var entry = key.GetValueKind() == System.Text.Json.JsonValueKind.String
                        ? entities.First(e => e.SceneId == key.GetValue<string>())
                        : entities.First(e => e.Id == key.GetValue<ulong>());
                    var comps = new JsonObject { ["icicle.SceneId"] = entry.SceneId };
                    foreach (var c in entry.Comps) comps[c] = new JsonObject();
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["entity"] = entry.Id,
                        ["sceneId"] = entry.SceneId,
                        ["components"] = comps,
                    });
                }
                case "world.schemas":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["components"] = new JsonArray(
                            new JsonObject { ["id"] = "icicle.Transform" },
                            new JsonObject { ["id"] = "icicle.Camera" },
                            new JsonObject { ["id"] = "icicle.PointLight" }),
                    });
                case "world.apply":
                {
                    var spawned = new JsonArray();
                    foreach (var node in p!["ops"]!.AsArray())
                    {
                        var op = (JsonObject)node!.DeepClone();
                        appliedOps.Add(op);
                        if (op["op"]?.GetValue<string>() == "spawn")
                        {
                            var sid = op["sceneId"]?.GetValue<string>() ?? $"entity-{nextId}";
                            var created = nextId++;
                            entities.Add((created, sid, null, ["icicle.Transform"]));
                            spawned.Add((JsonNode?)JsonValue.Create(created));
                        }
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["spawned"] = spawned,
                        ["inverse"] = new JsonArray(),
                    });
                }
                case "render.set_hidden":
                    hiddenSent.Add((JsonArray)p!["entities"]!.DeepClone());
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "host.set_clipboard":
                    return Task.FromResult<JsonNode?>(new JsonObject());
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var menus = new CorePanelTestHarness.StubMenuController();
        UiSurface? surface = null;
        var panel = new HierarchyPanel(new HierarchyPanelOptions(
            Selection: sel,
            Main: main,
            Game: game,
            World: () => main,
            Surface: () => surface,
            Menus: menus,
            AddPoint: () => Task.FromResult(new EntityAddPoint((100, 100), (1, 2, 3))),
            Rebuild: () => { },
            RequestFrame: () => { },
            Toast: _ => { },
            Store: new CorePanelTestHarness.MemoryLayoutStore()));

        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        await panel.OpenedAsync();
        await main.CurrentAsync();
        panel.Frame(default);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Hierarchy);
        surface = surf;
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Move root entity beta up sends reparent before alpha
        sel.Set(["beta"], "beta");
        var moveUp = await registry.RunAsync("entity.move-up", null, CommandSource.Protocol);
        Assert.True(moveUp.Ok);
        Assert.Contains(appliedOps, op => op["op"]?.GetValue<string>() == "reparent");

        // Derived entity cannot be renamed
        var badRename = await registry.RunAsync("entity.rename", new JsonObject
        {
            ["entity"] = "derived",
            ["name"] = "hacked",
        }, CommandSource.Protocol);
        Assert.False(badRename.Ok);

        // Toggle hidden syncs render.set_hidden
        Assert.True((await registry.RunAsync("hierarchy.toggle-hidden", new JsonObject
        {
            ["entities"] = new JsonArray("alpha"),
        }, CommandSource.Protocol)).Ok);
        panel.Frame(default);
        Assert.NotEmpty(hiddenSent);

        // Create empty spawns entity
        Assert.True((await registry.RunAsync("entity.create-empty", null, CommandSource.Protocol)).Ok);
        Assert.Contains(appliedOps, op => op["op"]?.GetValue<string>() == "spawn");

        // Delete skips derived entity cleanly
        sel.Set(["derived"], "derived");
        var delCountBefore = appliedOps.Count;
        await registry.RunAsync("entity.delete", null, CommandSource.Protocol);
        Assert.Equal(delCountBefore, appliedOps.Count);

        // Copy scene id succeeds for selected entity
        sel.Set(["alpha"], "alpha");
        Assert.True((await registry.RunAsync("entity.copy-scene-id", null, CommandSource.Protocol)).Ok);

        // Filter & two-frame memo check
        Assert.True((await registry.RunAsync("hierarchy.filter", new JsonObject { ["text"] = "beta" }, CommandSource.Protocol)).Ok);
        CorePanelTestHarness.BuildTwoFrames(tree);
    }

    [Fact]
    public async Task EntityCommandsCreatesSubSceneStreamingSourceAndReflectionProbePresets()
    {
        var spawnedOps = new List<JsonObject>();
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            if (method == "world.apply")
            {
                foreach (var node in p!["ops"]!.AsArray())
                {
                    if (node is JsonObject op && op["op"]?.GetValue<string>() == "spawn")
                        spawnedOps.Add((JsonObject)op.DeepClone());
                }
                return Task.FromResult<JsonNode?>(new JsonObject { ["inverse"] = new JsonArray() });
            }
            return Task.FromResult<JsonNode?>(new JsonObject());
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var cmds = new EntityCommands(new EntityCommandOptions(
            World: () => main,
            Surface: () => null,
            Menus: new CorePanelTestHarness.StubMenuController(),
            AddPoint: () => Task.FromResult(new EntityAddPoint((0, 0), (1, 2, 3)))));
        cmds.Registered = new HashSet<string>(StringComparer.Ordinal)
        {
            "icicle.SubScene",
            "icicle.StreamingSource",
            "icicle.ReflectionProbe",
        };
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        cmds.Register(registry);

        // CreateMenu exposes all three registered presets.
        var menuKeys = cmds.CreateMenu()
            .OfType<Menus.MenuCommand>()
            .Select(static c => c.Key)
            .ToArray();
        Assert.Contains("icicle.SubScene", menuKeys);
        Assert.Contains("icicle.StreamingSource", menuKeys);
        Assert.Contains("icicle.ReflectionProbe", menuKeys);

        // Sub-Scene includes icicle.SubScene + icicle.Volume + icicle.Transform.
        var subRes = await registry.RunAsync("entity.create", new JsonObject { ["component"] = "icicle.SubScene" }, CommandSource.Protocol);
        Assert.True(subRes.Ok, subRes.Message);
        var subComps = spawnedOps[^1]["components"]!.AsObject();
        Assert.True(subComps.ContainsKey("icicle.Transform"));
        Assert.True(subComps.ContainsKey("icicle.Volume"));
        Assert.True(subComps.ContainsKey("icicle.SubScene"));

        // Streaming Source includes icicle.StreamingSource + icicle.Transform.
        var srcRes = await registry.RunAsync("entity.create", new JsonObject { ["component"] = "icicle.StreamingSource" }, CommandSource.Protocol);
        Assert.True(srcRes.Ok, srcRes.Message);
        var srcComps = spawnedOps[^1]["components"]!.AsObject();
        Assert.True(srcComps.ContainsKey("icicle.Transform"));
        Assert.True(srcComps.ContainsKey("icicle.StreamingSource"));

        // Reflection Probe includes icicle.Transform + exact default fields.
        var probeRes = await registry.RunAsync("entity.create", new JsonObject { ["component"] = "icicle.ReflectionProbe" }, CommandSource.Protocol);
        Assert.True(probeRes.Ok, probeRes.Message);
        var probeComps = spawnedOps[^1]["components"]!.AsObject();
        Assert.True(probeComps.ContainsKey("icicle.Transform"));
        var probe = probeComps["icicle.ReflectionProbe"]!.AsObject();
        Assert.Equal([5.0, 5.0, 5.0], probe["halfExtents"]!.AsArray().Select(static n => n!.GetValue<double>()).ToArray());
        Assert.Equal(1.0, probe["blendDistance"]!.GetValue<double>());
        Assert.Equal(1, probe["boxProjection"]!.GetValue<int>());
        Assert.Equal(1.0, probe["intensity"]!.GetValue<double>());
        Assert.Equal(0, probe["priority"]!.GetValue<int>());
        Assert.Equal([0.0, 0.0, 0.0], probe["captureOffset"]!.AsArray().Select(static n => n!.GetValue<double>()).ToArray());
    }

    [Fact]
    public async Task HierarchyRowsAndPanelShowOverrideBadgeAndInvalidateBoundaryOnOverrideChange()
    {
        var hasOverrides = false;
        var cursor = 1;
        var pendingOverrideChange = false;

        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, _) =>
        {
            switch (method)
            {
                case "app.info":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["instance"] = "inst-1" });
                case "world.changes":
                {
                    var changed = new JsonArray();
                    if (pendingOverrideChange)
                    {
                        pendingOverrideChange = false;
                        changed.Add((JsonNode)new JsonObject
                        {
                            ["entity"] = 1,
                            ["components"] = new JsonArray("icicle.SceneOverrides"),
                        });
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["cursor"] = $"{cursor++}.0",
                        ["structural"] = new JsonArray(),
                        ["changed"] = changed,
                    });
                }
                case "world.hierarchy":
                {
                    var instComps = hasOverrides
                        ? new JsonArray("icicle.SceneInstance", "icicle.SceneOverrides", "icicle.Transform")
                        : new JsonArray("icicle.SceneInstance", "icicle.Transform");
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["entities"] = new JsonArray(
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 1,
                                ["parent"] = null,
                                ["sceneId"] = "hero-inst",
                                ["sceneInstance"] = true,
                                ["components"] = instComps,
                            },
                            (JsonNode)new JsonObject
                            {
                                ["entity"] = 2,
                                ["parent"] = 1,
                                ["sceneId"] = "hero-inst/mesh",
                                ["sceneInstance"] = false,
                                ["components"] = new JsonArray("icicle.MeshRenderer", "icicle.Transform"),
                            }),
                    });
                }
                case "log.read":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 0, ["records"] = new JsonArray() });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        UiSurface? surface = null;
        var panel = new HierarchyPanel(new HierarchyPanelOptions(
            Selection: sel,
            Main: main,
            Game: main,
            World: () => main,
            Surface: () => surface,
            Menus: new CorePanelTestHarness.StubMenuController(),
            AddPoint: () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))),
            Rebuild: () => { },
            RequestFrame: () => { },
            Toast: _ => { },
            Store: new CorePanelTestHarness.MemoryLayoutStore()));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        await panel.OpenedAsync();
        await main.Cache.PullAsync(force: true);
        await main.IndexAsync();
        panel.Frame(default);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Hierarchy);
        surface = surf;
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Initially no overrides: HasOverrides is false and no override-badge node exists.
        var initialRows = panel.CurrentRows();
        Assert.False(initialRows[0].HasOverrides);
        Assert.Null(tree.FindKey("override-badge"));

        // Add icicle.SceneOverrides via change feed -> WorldCache refreshes hierarchy & HierarchyPanel invalidates cleanly.
        hasOverrides = true;
        pendingOverrideChange = true;
        await main.Cache.PullAsync(force: true);
        await main.IndexAsync();
        panel.Frame(default);
        CorePanelTestHarness.BuildTwoFrames(tree);

        var updatedRows = panel.CurrentRows();
        Assert.True(updatedRows[0].HasOverrides);
        Assert.NotNull(tree.FindKey("override-badge"));

        // Removing icicle.SceneOverrides clears badge cleanly without stale BuildBoundary.
        hasOverrides = false;
        pendingOverrideChange = true;
        await main.Cache.PullAsync(force: true);
        await main.IndexAsync();
        panel.Frame(default);
        CorePanelTestHarness.BuildTwoFrames(tree);

        Assert.False(panel.CurrentRows()[0].HasOverrides);
        Assert.Null(tree.FindKey("override-badge"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnreadableHierarchyFileIsNotWrittenUntilAProjectOpenReadsItAndToastsOnceWhy(bool io)
    {
        const string bad = "expanded = [\"root\"";
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, _) => Task.FromResult<JsonNode?>(method switch
        {
            "world.changes" => new JsonObject { ["cursor"] = 1, ["hierarchy"] = new JsonArray(1, 2), ["structure"] = 1 },
            "world.hierarchy" => new JsonObject
            {
                ["entities"] = new JsonArray(
                    new JsonObject { ["entity"] = 1, ["parent"] = null, ["sceneId"] = "root", ["components"] = new JsonArray("icicle.Transform") },
                    new JsonObject { ["entity"] = 2, ["parent"] = 1, ["sceneId"] = "child", ["components"] = new JsonArray("icicle.Transform") }),
            },
            _ => new JsonObject(),
        });
        var store = new CorePanelTestHarness.MemoryLayoutStore { Text = bad };
        if (io) store.ReadError = new IOException("The file is locked by another process.");
        var toasts = new List<EditorToast>();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var panel = new HierarchyPanel(new HierarchyPanelOptions(
            Selection: sel,
            Main: main,
            Game: main,
            World: () => main,
            Surface: () => null,
            Menus: new CorePanelTestHarness.StubMenuController(),
            AddPoint: () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))),
            Rebuild: () => { },
            RequestFrame: () => { },
            Toast: toasts.Add,
            Store: store));

        await panel.OpenedAsync();
        await main.CurrentAsync();
        panel.Frame(default);

        // Selecting the child expands its parent for the session, but the file is never written.
        sel.Set(["child"], "child");
        panel.Frame(default);
        Assert.Equal(["root", "child"], panel.CurrentRows().Select(static r => r.Key));
        Assert.Equal(0, store.WriteCount);
        Assert.Equal(bad, store.Text);
        var toast = Assert.Single(toasts);
        Assert.Equal(ToastKind.Error, toast.Kind);
        Assert.Equal(MessageCatalog.EnUs.Format(I18nKeys.ShellFileUnreadable, ("file", "hierarchy.toml")), toast.Text(MessageCatalog.EnUs));
        Assert.Equal(io ? store.ReadError!.Message : Assert.ThrowsAny<FormatException>(() => TomlParser.Parse(bad)).Message, toast.Detail);

        // The next Project open that reads the file saves again; an empty file reads as no saved state.
        store.ReadError = null;
        store.Text = " \n\t\n";
        await panel.OpenedAsync();
        sel.Set([], null);
        panel.Frame(default);
        sel.Set(["child"], "child");
        panel.Frame(default);
        Assert.Single(toasts);
        Assert.Equal(1, store.WriteCount);
        Assert.Contains("root", store.Text, StringComparison.Ordinal);
    }
}
