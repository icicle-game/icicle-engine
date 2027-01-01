using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Render;
using Icicle.UI;
using Icicle.UI.Icons;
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

    private const string Hut = "Assets/Hut.scene";

    /// <summary>The Hierarchy of an App whose Project has a Scene of one Entity, <c>roof</c>.</summary>
    private static async Task<(RealAppRig Rig, HierarchyPanel Panel)> ShowAsync(Action<World>? spawn = null, params IReadOnlyList<PluginRef> plugins)
    {
        var rig = new RealAppRig(new Dictionary<string, string>
        {
            [Hut] = """
                format = "icicle.scene@1"

                [components]
                "icicle.Transform" = 1

                [[entities]]
                id = "roof"
                [entities.components."icicle.Transform"]
                """,
        }, plugins);
        var panel = new HierarchyPanel(new HierarchyPanelOptions(
            rig.Selection, rig.Main, rig.Game, () => rig.Main, () => rig.Surface, rig.Menus,
            static () => Task.FromResult(new EntityAddPoint((100, 100), (1, 2, 3))), static () => { }, static () => { }, rig.Services.Toast,
            static () => new CorePanelTestHarness.MemoryLayoutStore()));
        await rig.StartAsync(spawn);
        rig.Show((PanelIds.Hierarchy, panel));
        await rig.SettleAsync();
        return (rig, panel);
    }

    /// <summary>Puts an instance of the Scene in the World and waits for its part.</summary>
    private static async Task<string> PlaceHutAsync(RealAppRig rig)
    {
        await rig.SpawnAsync("hut", new JsonObject
        {
            ["icicle.Transform"] = new JsonObject(),
            ["icicle.SceneInstance"] = new JsonObject { ["scene"] = $"icicle.scene:{Hut}" },
        });
        await rig.UntilAsync(() => rig.Main.LastIndex is { } index && index.EntityOf("hut") is { } hut && index.Derived(hut).Length == 1);
        var shown = rig.Main.LastIndex!;
        return shown.IdOf(shown.Derived(shown.EntityOf("hut")!.Value)[0]);
    }

    [Fact]
    public void HierarchyRowsBuildsFoldedTreeAndPreservesAncestorChainWhenFiltering()
    {
        var index = BuildSampleIndex();
        Assert.Equal("PointLight", HierarchyRows.ShortName("icicle.PointLight"));
        Assert.True(HierarchyRows.Matches("t:camera", "child-a", ["icicle.Camera"]));
        Assert.False(HierarchyRows.Matches("t:mesh", "child-a", ["icicle.Camera"]));

        // Collapsed root hides children
        var closed = HierarchyRows.Build(index, _ => false, string.Empty, new());
        Assert.Equal(["root", "prefab"], closed.Select(r => r.Key).ToArray());
        Assert.Equal(HierarchyFold.Closed, closed[0].Fold);
        Assert.True(closed[1].Instance);

        // Open prefab exposes derived child flagged Derived=true
        var opened = HierarchyRows.Build(index, id => id == "prefab", string.Empty, new());
        Assert.Equal(["root", "prefab", "derived-mesh"], opened.Select(r => r.Key).ToArray());
        Assert.True(opened[2].Derived);
        Assert.False(opened[1].Derived);

        // Filter keeps ancestor chain as Context=true even when folded
        var filtered = HierarchyRows.Build(index, _ => false, "t:PointLight", new());
        Assert.Equal(["root", "child-b"], filtered.Select(r => r.Key).ToArray());
        Assert.True(filtered[0].Context);
        Assert.False(filtered[1].Context);
    }

    [Fact]
    public async Task AnEntityHasTheIconThatAComponentOfTheGameBrings()
    {
        var goal = ComponentDefinition.DefineTag("game.Goal", icon: "pin", iconRank: 100);
        var (rig, panel) = await ShowAsync(world =>
        {
            world.Spawn(CoreComponents.SceneId.Init("end"), CoreComponents.Transform.Init(), CameraComponents.Camera.Init(), goal.Init());
            world.Spawn(CoreComponents.SceneId.Init("eye"), CoreComponents.Transform.Init(), CameraComponents.Camera.Init());
        }, new PluginDefinition("game", register: [goal]));
        await using var _ = rig;
        Assert.Equal([IconName.Pin, IconName.Camera], panel.CurrentRows().Select(static row => row.Icon));
    }

    [Fact]
    public async Task RowSetSeparatesDurableSceneIdsFromEphemeralRefsAndFollowsRenames()
    {
        await using var rig = new RealAppRig();
        var (main, game) = (rig.Main, rig.Game);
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

    /// <summary>A ground may have thousands of tiles and trees, which nobody wants to scroll past or change one by one, and so may a Tile Map.</summary>
    [Theory]
    [InlineData("icicle.TerrainTile")]
    [InlineData("icicle.TileMapPiece")]
    public void ThePiecesOfAGroundAreNotListedAndATileStandsForIt(string piece)
    {
        // The ground, a tile of it, a tree on it, and a lamp that somebody put there.
        var index = new EntityIndex(
            [1, 2, 3, 4], [], new() { [2] = 1, [4] = 1 }, new() { [1] = [2, 4] },
            new() { [1] = "ground", [4] = "lamp" }, new(StringComparer.Ordinal) { ["ground"] = 1, ["lamp"] = 4 },
            new() { [1] = [], [2] = [piece], [3] = ["icicle.PlantTrunk"], [4] = [] });
        Assert.Equal<ulong>([1, 4], index.Order);
        Assert.Equal<ulong>([4], index.ChildrenOf(1));
        Assert.Equal((1ul, 4ul), (index.Promoted(2), index.Promoted(4)));
        Assert.Equal<ulong>([2], index.Derived(1));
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
        var ids = Enumerable.Range(1, 2_000).Select(static i => $"e{i}").ToArray();
        var (rig, panel) = await ShowAsync(world =>
        {
            foreach (var id in ids) world.Spawn(CoreComponents.SceneId.Init(id));
        });
        await using var _ = rig;
        rig.Selection.Set(ids, "e1");
        await rig.RunAsync("hierarchy.toggle-hidden", new JsonObject
        {
            ["entities"] = new JsonArray([.. ids.Select(static id => (JsonNode?)JsonValue.Create(id))]),
        });
        await rig.SettleAsync();
        Assert.Equal(2_000, Assert.Single(rig.Sent("render.set_hidden"))["entities"]!.AsArray().Count);

        var allocated = Allocations.Measure(() =>
        {
            for (var i = 0; i < 100; i++) panel.Frame(default);
        });

        Assert.True(allocated < 64 * 1024, $"100 frames allocated {allocated} bytes");
        Assert.Single(rig.Sent("render.set_hidden"));
    }

    [Fact]
    public async Task EntityCommandsReorderHideCreateAndCopyButLeaveThePartsOfASceneInstance()
    {
        var (rig, panel) = await ShowAsync(static world =>
        {
            world.Spawn(CoreComponents.SceneId.Init("alpha"), CoreComponents.Transform.Init());
            world.Spawn(CoreComponents.SceneId.Init("beta"), CoreComponents.Transform.Init());
        });
        await using var _ = rig;
        var roof = await PlaceHutAsync(rig);
        string Rows() => string.Join(' ', panel.CurrentRows().Select(static r => r.Key));
        Assert.Equal("alpha beta hut", Rows());

        rig.Selection.Set(["beta"], "beta");
        await rig.RunAsync("entity.move-up");
        await rig.UntilAsync(() => Rows() == "beta alpha hut");

        Assert.False((await rig.TryAsync("entity.rename", new JsonObject { ["entity"] = roof, ["name"] = "hacked" })).Ok);

        await rig.RunAsync("hierarchy.toggle-hidden", new JsonObject { ["entities"] = new JsonArray("alpha") });
        await rig.SettleAsync();
        Assert.Equal(rig.Main.LastIndex!.EntityOf("alpha"), Assert.Single(rig.Sent("render.set_hidden")[^1]["entities"]!.AsArray())!.GetValue<ulong>());

        await rig.RunAsync("entity.create-empty");
        await rig.UntilAsync(() => rig.World().Roots().Count == 4);

        rig.Selection.Set([roof], roof);
        await rig.RunAsync("entity.delete");
        await rig.SettleAsync();
        Assert.Equal(roof, Assert.Single(rig.Selection.Current.Ids));
        Assert.NotNull(rig.Main.LastIndex!.EntityOf(roof));

        rig.Selection.Set(["alpha"], "alpha");
        Assert.Equal("alpha", (await rig.RunAsync("entity.copy-scene-id"))!["text"]!.GetValue<string>());

        await rig.RunAsync("hierarchy.filter", new JsonObject { ["text"] = "beta" });
        await rig.UntilAsync(() => Rows() == "beta");
    }

    [Fact]
    public async Task RenamingAPartOfASceneInstanceSaysWhyNotAndIsGreyed()
    {
        var (rig, _) = await ShowAsync();
        await using var __ = rig;
        var roof = await PlaceHutAsync(rig);
        string? Reason() => rig.Registry.Get("entity.rename")!.Enabled!(rig.Registry.CreateContext(CommandSource.ContextMenu, interactive: true))?.Invoke(MessageCatalog.EnUs);
        Assert.Equal("Requires a selection", Reason());

        rig.Selection.Set(["hut"], "hut");
        Assert.Null(Reason());
        rig.Selection.Set([roof], roof);
        Assert.Equal("Requires an entity that is not part of a scene instance", Reason());

        rig.Services.Receipts.Clear();
        await rig.TryAsync("entity.rename", source: CommandSource.Key, interactive: true);
        Assert.Equal(["Can't rename part of a scene instance: its scene defines it."], rig.Services.Statuses);

        // A caller that names the Entity is not held to the Selection.
        await rig.RunAsync("entity.rename", new JsonObject { ["entity"] = "hut", ["name"] = "cabin" });
    }

    [Fact]
    public async Task AGroupIsInTheMiddleOfItsEntitiesBeforeTheAppSteps()
    {
        var (rig, _) = await ShowAsync();
        await using var __ = rig;
        rig.Stepping = false;
        static JsonObject At(double x) => new() { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(x, 0, 0) } };
        await rig.SpawnAsync("cart", At(3));
        await rig.SpawnAsync("near", At(1), "cart");
        await rig.SpawnAsync("far", At(8));
        rig.Selection.Set(["near", "far"], "far");

        await rig.RunAsync("entity.group");
        var group = Assert.Single(rig.Selection.Current.Ids);
        Assert.Equal([6.0, 0.0, 0.0], (await rig.ComponentAsync(group, "icicle.Transform"))!["translation"]!.AsArray().Select(static n => n!.GetValue<double>()));
    }

    [Theory]
    [InlineData("sub-scene", "icicle.SubScene", "icicle.Volume")]
    [InlineData("streaming-source", "icicle.StreamingSource", null)]
    [InlineData("reflection-probe", "icicle.ReflectionProbe", null)]
    [InlineData("camera", "icicle.Camera", null)]
    [InlineData("sprite", "icicle.Sprite", null)]
    [InlineData("ui-camera", "icicle.Camera", "icicle.Projection")]
    public async Task TheCreateMenuMakesAnEntityWithTheComponentsOfItsKind(string kind, string component, string? also)
    {
        var (rig, _) = await ShowAsync(plugins: kind == "ui-camera" ? [new PluginDefinition(UiPlugin.PluginId, register: [UiRuntime.Resource])] : []);
        await using var __ = rig;
        await rig.RunAsync("entity.add-menu");
        var entry = Assert.Single(Commands(rig.Menus.LastMenu!.Entries), c => c.Key == kind);

        await rig.RunAsync(entry.Command, (JsonObject)entry.Args!);

        var made = Assert.Single(rig.Selection.Current.Ids);
        Assert.Equal([1.0, 2.0, 3.0], (await rig.ComponentAsync(made, "icicle.Transform"))!["translation"]!.AsArray().Select(static n => n!.GetValue<double>()));
        Assert.NotNull(await rig.ComponentAsync(made, component));
        if (also is not null) Assert.NotNull(await rig.ComponentAsync(made, also));
        if (kind == "ui-camera")
        {
            var camera = (await rig.ComponentAsync(made, component))!;
            Assert.Equal(("icicle.ui", 100, "none"), ((string?)camera["path"], (int)camera["order"]!, (string?)camera["clear"]));
            Assert.Equal("orthographic", (string?)(await rig.ComponentAsync(made, "icicle.Projection"))!["kind"]);
        }
        if (kind != "reflection-probe") return;
        var probe = (await rig.ComponentAsync(made, component))!;
        Assert.Equal([5.0, 5.0, 5.0], probe["halfExtents"]!.AsArray().Select(static n => n!.GetValue<double>()));
        Assert.Equal(1.0, probe["blendDistance"]!.GetValue<double>());
        Assert.Equal(1, probe["boxProjection"]!.GetValue<int>());
        Assert.Equal(1.0, probe["intensity"]!.GetValue<double>());
        Assert.Equal(0, probe["priority"]!.GetValue<int>());
        Assert.Equal([0.0, 0.0, 0.0], probe["captureOffset"]!.AsArray().Select(static n => n!.GetValue<double>()));
    }

    [Fact]
    public async Task AProjectWithoutTheUiPluginIsNotOfferedACameraThatDrawsUi()
    {
        var (rig, _) = await ShowAsync();
        await using var __ = rig;
        await rig.RunAsync("entity.add-menu");
        var kinds = Commands(rig.Menus.LastMenu!.Entries).Select(static c => c.Key).ToList();
        Assert.Contains("camera", kinds);
        Assert.DoesNotContain("ui-camera", kinds);
    }

    private static IEnumerable<MenuCommand> Commands(IEnumerable<MenuEntry> entries) => entries.SelectMany(static e => e switch
    {
        MenuCommand command => [command],
        MenuSubmenu sub => Commands(sub.Items),
        _ => Enumerable.Empty<MenuCommand>(),
    });

    [Fact]
    public async Task ASceneInstanceShowsABadgeWhileItHasOverrides()
    {
        var (rig, panel) = await ShowAsync();
        await using var _ = rig;
        var roof = await PlaceHutAsync(rig);
        await rig.SettleAsync();
        Assert.False(panel.CurrentRows()[0].HasOverrides);
        Assert.Null(rig.Tree.FindKey("override-badge"));

        var moved = await rig.Main.CallAsync("world.mutate_components", new JsonObject
        {
            ["entity"] = roof,
            ["components"] = new JsonObject { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(0, 3, 0) } },
        });
        await rig.UntilAsync(() => rig.Tree.FindKey("override-badge") is not null);
        Assert.True(panel.CurrentRows()[0].HasOverrides);

        await rig.Main.CallAsync("world.apply", new JsonObject { ["ops"] = moved!["inverse"]!.DeepClone() });
        await rig.UntilAsync(() => rig.Tree.FindKey("override-badge") is null);
        Assert.False(panel.CurrentRows()[0].HasOverrides);
    }
}
