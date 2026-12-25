using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class ScenePathMapTests
{
    private const string GunToml = """
        id = "pm10000001"
        format = "icicle.scene@1"

        [components]
        "game.Armor" = 1

        [[entities]]
        id = "mount"

        [entities.components."game.Armor"]
        value = 1
        """;

    private const string SoldierToml = """
        id = "pm10000002"
        format = "icicle.scene@1"

        [components]
        "game.Armor" = 1
        "icicle.SceneInstance" = 1
        "icicle.SceneOverrides" = 1

        [[entities]]
        id = "sight"

        [entities.components."game.Armor"]
        value = 50

        [[entities]]
        id = "gun"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/gun.scene"

        [entities.components."icicle.SceneOverrides".versions]
        "game.Armor" = 1

        [entities.components."icicle.SceneOverrides".entities.mount.set."game.Armor"]
        value = 5
        """;

    private const string ShopToml = """
        id = "pm10000003"
        format = "icicle.scene@1"

        [components]
        "game.Armor" = 1

        [[entities]]
        id = "counter"

        [entities.components."game.Armor"]
        value = 50
        """;

    private const string ZoneOuterToml = """
        id = "pm10000004"
        format = "icicle.scene@1"

        [components]
        "game.Armor" = 1

        [[entities]]
        id = "floor"

        [entities.components."game.Armor"]
        value = 10
        """;

    // Two top-level Scene Instances whose ids nest, "zone" and "zone/shop", and a plain Entity "zone/x" beside them.
    private const string CompoundToml = """
        id = "pm10000005"
        format = "icicle.scene@1"

        [components]
        "game.Armor" = 1
        "icicle.SceneInstance" = 1

        [[entities]]
        id = "zone/x"

        [entities.components."game.Armor"]
        value = 4

        [[entities]]
        id = "zone"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/zone_outer.scene"

        [[entities]]
        id = "zone/shop"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/shop.scene"
        """;

    private const string ZoneToml = """
        id = "pm10000006"
        format = "icicle.scene@1"

        [components]
        "icicle.SceneInstance" = 1

        [[entities]]
        id = "shop"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/shop.scene"
        """;

    private const string OuterToml = """
        id = "pm10000007"
        format = "icicle.scene@1"

        [components]
        "icicle.SceneInstance" = 1

        [[entities]]
        id = "zone"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/zone.scene"
        """;

    private const string VariantToml = """
        id = "pm10000008"
        format = "icicle.scene@1"
        base = "icicle.scene:assets/soldier.scene"

        [components]
        "game.Armor" = 1

        [[entities]]
        id = "badge"

        [entities.components."game.Armor"]
        value = 3
        """;

    // "door" points at a Scene that fails to load, with a plain Entity "door/x" beside it; "gate" carries Scene Overrides
    // that are not a valid set.
    private const string HolderToml = """
        id = "pm10000009"
        format = "icicle.scene@1"

        [components]
        "game.Armor" = 1
        "icicle.SceneInstance" = 1
        "icicle.SceneOverrides" = 1

        [[entities]]
        id = "wall"

        [entities.components."game.Armor"]
        value = 2

        [[entities]]
        id = "door/x"

        [entities.components."game.Armor"]
        value = 3

        [[entities]]
        id = "door"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/broken.scene"

        [[entities]]
        id = "gate"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/gun.scene"

        [entities.components."icicle.SceneOverrides"]
        entities = 5
        """;

    // "zone" and "zone/shop" again, but "zone/shop" points at a Scene that fails to load.
    private const string BrokenSiblingToml = """
        id = "pm10000010"
        format = "icicle.scene@1"

        [components]
        "icicle.SceneInstance" = 1

        [[entities]]
        id = "zone"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/zone_outer.scene"

        [[entities]]
        id = "zone/shop"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/broken.scene"
        """;

    private static readonly ComponentDefinition Armor = ComponentDefinition.Define(
        "game.Armor",
        ComponentSchema.Create(("value", FieldSchema.I32.Default(10))));

    private static MemoryAssetSource Source() => MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
    {
        ["assets/gun.scene"] = GunToml,
        ["assets/soldier.scene"] = SoldierToml,
        ["assets/shop.scene"] = ShopToml,
        ["assets/zone_outer.scene"] = ZoneOuterToml,
        ["assets/compound.scene"] = CompoundToml,
        ["assets/zone.scene"] = ZoneToml,
        ["assets/outer.scene"] = OuterToml,
        ["assets/variant.scene"] = VariantToml,
        ["assets/holder.scene"] = HolderToml,
        ["assets/broken.scene"] = "this is not a scene",
        ["assets/broken_sibling.scene"] = BrokenSiblingToml,
    });

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            var registry = App.Assemble([new PluginDefinition("game.scenePaths", register: [Armor, Source()])]).Registry;
            World = new World(registry);
            Assets = new AssetStore(registry);
            World.InsertObjectResource(AssetStore.Resource, Assets);
        }

        public World World { get; }
        public AssetStore Assets { get; }

        public async Task<ScenePathMap> MapAsync(string scene, SceneOverrideSet? overrides = null)
        {
            var handle = Assets.Load($"icicle.scene:assets/{scene}");
            await Assets.SettledAsync();
            Assets.ApplyPending();
            Assert.Equal(AssetState.Ready, Assets.GetState(new AssetHandle(handle)));
            var instance = World.Spawn(SceneComponents.SceneInstance.Init(("scene", handle)));
            if (overrides is not null) World.Insert(instance, SceneComponents.SceneOverrides.Init(overrides));
            return ScenePathMap.Of(World, instance);
        }

        public void Dispose()
        {
            World.Dispose();
            Assets.Dispose();
        }
    }

    private static SceneAddedEntity Added(string id, string? parent) =>
        new(id, parent, new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 7 } });

    private static SceneOverrideSet WithAdded(params SceneAddedEntity[] added) =>
        new(versions: new Dictionary<string, int> { ["game.Armor"] = 1 }, addedEntities: added);

    [Fact]
    public async Task NestedPathsResolveInsideTheirOwnerWithTheOwnersOwnOverridesApplied()
    {
        using var f = new Fixture();
        var paths = await f.MapAsync("soldier.scene");

        var sight = paths.Find("sight")!;
        Assert.Equal(ScenePathSource.Base, sight.Source);
        Assert.Empty(sight.Owners);
        Assert.Equal(50, sight.Components["game.Armor"]!["value"]!.GetValue<long>());

        var mount = paths.Find("gun/mount")!;
        Assert.Equal(ScenePathSource.NestedInstance, mount.Source);
        Assert.Equal(["gun"], mount.Owners);
        Assert.Equal(5, mount.Components["game.Armor"]!["value"]!.GetValue<long>());

        Assert.Equal(ScenePathSource.Base, paths.Find("gun")!.Source);
        Assert.Null(paths.Find("mount"));
        Assert.Null(paths.Find("gun/nothing"));
    }

    [Fact]
    public async Task AnAddedEntityLandsInTheInstanceItsParentChainEndsIn()
    {
        using var f = new Fixture();
        var paths = await f.MapAsync("soldier.scene", WithAdded(Added("sight", "gun/mount"), Added("dot", "sight")));

        Assert.Equal("gun/sight", paths.Added(0).Path);
        Assert.Equal(["gun"], paths.Added(0).Owners);
        Assert.Equal("gun/dot", paths.Added(1).Path);

        var dot = paths.Find("gun/dot")!;
        Assert.Equal(ScenePathSource.AddedEntity, dot.Source);
        Assert.Equal(1, dot.AddedIndex);
        Assert.Null(paths.Find("dot"));
        Assert.Equal(ScenePathSource.Base, paths.Find("sight")!.Source);
    }

    [Fact]
    public async Task TheLongestInstancePrefixOwnsAPath()
    {
        using var f = new Fixture();
        var paths = await f.MapAsync("compound.scene", WithAdded(Added("sight", "mount"), Added("mount", "zone/shop/counter")));

        Assert.Equal(["zone/shop"], paths.Find("zone/shop/counter")!.Owners);
        Assert.Equal(["zone"], paths.Find("zone/floor")!.Owners);
        Assert.Equal("zone/shop/sight", paths.Added(0).Path);
        Assert.Equal("zone/shop/mount", paths.Added(1).Path);
    }

    [Theory]
    [InlineData("plate", "zone/shop/plate")]
    [InlineData("shop/plate", "zone/shop/plate")]
    [InlineData("zone/shop/plate", "zone/shop/plate")]
    [InlineData("zone/plate", "zone/shop/plate")]
    public async Task AnAddedEntityIdDropsEachOwnerPrefixInTurn(string id, string expectedPath)
    {
        using var f = new Fixture();
        var paths = await f.MapAsync("outer.scene", WithAdded(Added(id, "zone/shop/counter")));

        Assert.Equal(["zone", "zone/shop"], paths.Find("zone/shop/counter")!.Owners);
        Assert.Equal(expectedPath, paths.Added(0).Path);
        Assert.Equal(["zone", "zone/shop"], paths.Added(0).Owners);
    }

    [Fact]
    public async Task AVariantsOwnEntitiesComeFromTheVariant()
    {
        using var f = new Fixture();
        var paths = await f.MapAsync("variant.scene");

        Assert.Equal(ScenePathSource.Variant, paths.Find("badge")!.Source);
        Assert.Equal(ScenePathSource.Base, paths.Find("sight")!.Source);
        Assert.Equal(ScenePathSource.NestedInstance, paths.Find("gun/mount")!.Source);
    }

    [Theory]
    [InlineData("door/frame")]
    [InlineData("gate/mount")]
    public async Task APathThroughANestedSceneThatCannotBeResolvedIsAnErrorNotAMiss(string path)
    {
        using var f = new Fixture();
        var paths = await f.MapAsync("holder.scene");

        Assert.Equal(ScenePathSource.Base, paths.Find("wall")!.Source);
        Assert.Throws<SceneError>(() => paths.Find(path));
    }

    [Theory]
    [InlineData("gun/mount", "gun/sight")]
    [InlineData("arm/gun", "arm/gun/sight")]
    [InlineData("group/mount", "sight")]
    public void OuterOverridesReachAnInnerAddedEntityAtThePathItLandsAt(string parent, string landsAt)
    {
        var registry = App.Assemble([new PluginDefinition("game.scenePaths", register: [Armor])]).Registry;
        var inner = WithAdded(Added("sight", parent));
        var innerPaths = new ScenePathMap([new ScenePath(landsAt, ScenePathSource.AddedEntity, [], AddedIndex: 0)]);
        SceneOverrideSet SetArmor(string path) => new(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                [path] = new SceneEntityOverride(set: new Dictionary<string, JsonNode?> { ["game.Armor"] = new JsonObject { ["value"] = 33 } }),
            });

        var edited = SceneOverrides.Merge(registry, inner, SetArmor(landsAt), innerPaths);
        Assert.Empty(edited.Entities);
        Assert.Equal(33, Assert.Single(edited.AddedEntities).Components["game.Armor"]!["value"]!.GetValue<int>());

        Assert.True(SceneOverrides.Merge(registry, inner, new SceneOverrideSet(removedEntities: [landsAt]), innerPaths).IsEmpty);

        var elsewhere = SceneOverrides.Merge(registry, inner, SetArmor($"{parent}/sight/x"), innerPaths);
        Assert.Equal([$"{parent}/sight/x"], elsewhere.Entities.Keys);
        Assert.Equal(7, Assert.Single(elsewhere.AddedEntities).Components["game.Armor"]!["value"]!.GetValue<int>());
    }

    [Fact]
    public void RevertingAPathTakesTheAddedEntitiesAtOrBelowItAndNoOthers()
    {
        var overrides = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["sight"] = new SceneEntityOverride(set: new Dictionary<string, JsonNode?> { ["game.Armor"] = new JsonObject { ["value"] = 99 } }),
            },
            addedEntities: [Added("sight", "gun/mount"), Added("dot", "sight")]);
        var paths = new ScenePathMap(
        [
            new ScenePath("gun/sight", ScenePathSource.AddedEntity, ["gun"], AddedIndex: 0),
            new ScenePath("gun/dot", ScenePathSource.AddedEntity, ["gun"], AddedIndex: 1),
        ]);

        var (rootSight, rest) = SceneOverrides.SplitOverrides(overrides, "sight", null, null, paths);
        Assert.Equal(["sight"], rootSight.Entities.Keys);
        Assert.Empty(rootSight.AddedEntities);
        Assert.Equal(2, rest.AddedEntities.Count);

        var (gunSight, others) = SceneOverrides.SplitOverrides(overrides, "gun/sight", null, null, paths);
        Assert.Equal(["sight", "dot"], gunSight.AddedEntities.Select(static a => a.Id));
        Assert.Empty(gunSight.Entities);
        Assert.Equal(["sight"], others.Entities.Keys);
    }

    // Each entry is an override, a removal, and an added Entity hung on it.
    private static SceneOverrideSet OnEntry(string entry) => new(
        versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
        entities: new Dictionary<string, SceneEntityOverride>
        {
            [entry] = new SceneEntityOverride(set: new Dictionary<string, JsonNode?> { ["game.Armor"] = new JsonObject { ["value"] = 33 } }),
        },
        removedEntities: [entry],
        addedEntities: [Added("add", entry)]);

    [Theory]
    [InlineData("compound.scene", "zone", "zone/floor", true)]
    [InlineData("compound.scene", "zone", "zone/ghost", true)]
    [InlineData("compound.scene", "zone", "zone/shop/counter", false)]
    [InlineData("compound.scene", "zone", "zone/x", false)]
    [InlineData("compound.scene", "zone/x", "zone/x/y", false)]
    [InlineData("outer.scene", "zone", "zone/shop/counter", true)]
    public async Task RevertingAPathTakesWhatItsInstanceOwnsNotWhatSharesItsPrefix(string scene, string target, string entry, bool taken)
    {
        using var f = new Fixture();
        var overrides = OnEntry(entry);
        var paths = await f.MapAsync(scene, overrides);

        var (extracted, remaining) = SceneOverrides.SplitOverrides(overrides, target, null, null, paths);

        var (owned, other) = taken ? (extracted, remaining) : (remaining, extracted);
        Assert.Equal([entry], owned.Entities.Keys);
        Assert.Equal([entry], owned.RemovedEntities);
        Assert.Equal(["add"], owned.AddedEntities.Select(static a => a.Id));
        Assert.True(other.IsEmpty);
    }

    [Fact]
    public async Task RevertingAnEntityBesideAnInstanceNeverReadsThatInstancesScene()
    {
        using var f = new Fixture();
        var overrides = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["door/x/y"] = new SceneEntityOverride(set: new Dictionary<string, JsonNode?> { ["game.Armor"] = new JsonObject { ["value"] = 33 } }),
            },
            removedEntities: ["door/x/y"]);
        var paths = await f.MapAsync("holder.scene", overrides);

        var (extracted, remaining) = SceneOverrides.SplitOverrides(overrides, "door/x", null, null, paths);

        Assert.True(extracted.IsEmpty);
        Assert.Equal(["door/x/y"], remaining.Entities.Keys);
        Assert.Equal(["door/x/y"], remaining.RemovedEntities);
    }

    [Theory]
    [InlineData("compound.scene", "zone/floor", true)]
    [InlineData("compound.scene", "zone/shop/counter", false)]
    [InlineData("compound.scene", "zone/x", false)]
    [InlineData("outer.scene", "zone/shop/counter", true)]
    public async Task AnOuterRemovalDropsTheInnerEntriesItsInstanceOwnsNotWhatSharesItsPrefix(string scene, string entry, bool dropped)
    {
        using var f = new Fixture();
        var inner = OnEntry(entry);
        var innerPaths = await f.MapAsync(scene, inner);

        var merged = SceneOverrides.Merge(f.World.Registry, inner, new SceneOverrideSet(removedEntities: ["zone"]), innerPaths);

        Assert.Equal(dropped ? [] : [entry], merged.Entities.Keys);
        Assert.Equal(dropped ? [] : ["add"], merged.AddedEntities.Select(static a => a.Id));
    }
    [Fact]
    public async Task AnAddedEntityWhoseIdSharesAnInstancesPrefixIsNotInsideIt()
    {
        using var f = new Fixture();
        var overrides = WithAdded(Added("zone/add", null), Added("kid", "zone/add"));
        var paths = await f.MapAsync("compound.scene", overrides);

        var (extracted, remaining) = SceneOverrides.SplitOverrides(overrides, "zone", null, null, paths);
        Assert.True(extracted.IsEmpty);
        Assert.Equal(["zone/add", "kid"], remaining.AddedEntities.Select(static a => a.Id));

        var merged = SceneOverrides.Merge(f.World.Registry, overrides, new SceneOverrideSet(removedEntities: ["zone"]), paths);
        Assert.Equal(["zone/add", "kid"], merged.AddedEntities.Select(static a => a.Id));
    }

    [Fact]
    public void ApplyingOverridesFoldsNothingIntoAnInstanceThatOnlySharesAPathsPrefix()
    {
        using var f = new Fixture();
        var overrides = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["zone/shop/counter"] = new SceneEntityOverride(set: new Dictionary<string, JsonNode?> { ["game.Armor"] = new JsonObject { ["value"] = 33 } }),
            },
            removedEntities: ["zone/shop"],
            addedEntities: [Added("zone/add", null), Added("kid", "zone/add")]);

        var applied = SceneOverrides.ApplyToDocument(f.World, SceneCodec.ParseRaw(CompoundToml), overrides);

        var entities = applied["entities"]!.AsArray().ToDictionary(static e => e!["id"]!.GetValue<string>(), static e => e!["components"]!);
        Assert.Equal(["zone/x", "zone", "zone/add", "kid"], entities.Keys);
        Assert.Null(entities["zone"]["icicle.SceneOverrides"]);
        Assert.Equal("zone/add", entities["kid"]["icicle.ChildOf"]!["parent"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("gun/mount", "gun/")]
    public async Task AnAddedSceneInstanceOwnsThePathsBelowItLikeABaseInstance(string? parent, string at)
    {
        using var f = new Fixture();
        var overrides = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1, ["icicle.SceneInstance"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                [$"{at}turret/counter"] = SetArmor(33),
                [$"{at}turret/side/counter"] = SetArmor(44),
            },
            addedEntities: [AddedInstance("turret", parent, "shop.scene"), AddedInstance("turret/side", parent, "shop.scene")]);
        await f.MapAsync("shop.scene");
        var paths = await f.MapAsync("soldier.scene", overrides);

        string[] outer = parent is null ? [] : ["gun"];
        Assert.Equal([.. outer, $"{at}turret"], paths.OwnersOf($"{at}turret/counter"));
        Assert.Equal([.. outer, $"{at}turret/side"], paths.OwnersOf($"{at}turret/side/counter"));

        var (extracted, remaining) = SceneOverrides.SplitOverrides(overrides, $"{at}turret", null, null, paths);

        Assert.Equal([$"{at}turret/counter"], extracted.Entities.Keys);
        Assert.Equal(["turret"], extracted.AddedEntities.Select(static a => a.Id));
        Assert.Equal([$"{at}turret/side/counter"], remaining.Entities.Keys);
        Assert.Equal(["turret/side"], remaining.AddedEntities.Select(static a => a.Id));
    }

    private static SceneAddedEntity AddedInstance(string id, string? parent, string scene, SceneOverrideSet? own = null)
    {
        var components = new JsonObject { ["icicle.SceneInstance"] = new JsonObject { ["scene"] = $"icicle.scene:assets/{scene}" } };
        if (own is not null) components["icicle.SceneOverrides"] = own.ToJson();
        return new SceneAddedEntity(id, parent, components);
    }

    private static SceneEntityOverride SetArmor(int value) =>
        new(set: new Dictionary<string, JsonNode?> { ["game.Armor"] = new JsonObject { ["value"] = value } });

    private static async Task<App> StartAppAsync()
    {
        var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("game.scenePaths", requires: [InspectionPlugin.Instance], register: [Armor, Source()])],
            Mode: AppMode.Edit));
        await app.StartAsync();
        foreach (var scene in new[] { "soldier", "shop", "zone", "broken_sibling" }) app.Assets.Load($"icicle.scene:assets/{scene}.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        return app;
    }

    private static Entity SpawnInstance(App app, string id, string scene, SceneOverrideSet overrides)
    {
        var instance = app.World.Spawn(
            CoreComponents.SceneId.Init(id),
            SceneComponents.SceneInstance.Init(("scene", app.Assets.Lookup($"icicle.scene:assets/{scene}")!.Value)),
            SceneComponents.SceneOverrides.Init(overrides));
        // One Step per nesting level: the instance, "gun" in it, an instance added in "gun", and "shop" in that one.
        for (var i = 0; i < 4; i++) app.Step(1.0 / 60.0);
        return instance;
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("gun/mount", "gun/")]
    public async Task OverridesUnderAnAddedSceneInstanceApplyWhenItSpawns(string? parent, string at)
    {
        await using var app = await StartAppAsync();
        SpawnInstance(app, "root", "soldier.scene", new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1, ["icicle.SceneInstance"] = 1, ["icicle.SceneOverrides"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                [$"{at}turret/counter"] = SetArmor(33),
                [$"{at}turret/side/counter"] = SetArmor(44),
            },
            removedEntities: [$"{at}turret/bare/counter"],
            addedEntities:
            [
                AddedInstance("turret", parent, "shop.scene", own: new SceneOverrideSet(
                    versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
                    entities: new Dictionary<string, SceneEntityOverride> { ["counter"] = SetArmor(5) })),
                AddedInstance("turret/side", parent, "shop.scene"),
                AddedInstance("turret/bare", parent, "shop.scene"),
            ]));

        int ArmorOf(string path) => (int)app.World.Get(app.World.FindBySceneId(path)!.Value, Armor)!["value"]!;
        Assert.Equal(33, ArmorOf($"root/{at}turret/counter"));
        Assert.Equal(44, ArmorOf($"root/{at}turret/side/counter"));
        Assert.NotNull(app.World.FindBySceneId($"root/{at}turret/bare"));
        Assert.Null(app.World.FindBySceneId($"root/{at}turret/bare/counter"));
    }

    [Fact]
    public async Task AnEditInsideAnAddedSceneInstanceLeavesTheWorldItSpawnsAsAgain()
    {
        await using var app = await StartAppAsync();
        var root = SpawnInstance(app, "root", "shop.scene", new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["icicle.SceneInstance"] = 1, ["icicle.SceneOverrides"] = 1 },
            addedEntities:
            [
                AddedInstance("squad", null, "soldier.scene", own: new SceneOverrideSet(
                    versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
                    entities: new Dictionary<string, SceneEntityOverride> { ["sight"] = SetArmor(5) })),
            ]));
        var world = app.World;

        await new ProtocolClient(app.Inspection!.CreateHandler()).ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"mutate","entity":"root/squad/gun/mount","components":{"game.Armor":{"value":9}}}]
            """)!.AsArray());

        (int Sight, int Mount, string Overrides) Squad() => (
            (int)world.Get(world.FindBySceneId("root/squad/sight")!.Value, Armor)!["value"]!,
            (int)world.Get(world.FindBySceneId("root/squad/gun/mount")!.Value, Armor)!["value"]!,
            world.GetObject<SceneOverrideSet>(world.FindBySceneId("root/squad")!.Value, SceneComponents.SceneOverrides)!.ToJson().ToJsonString());
        var edited = Squad();
        Assert.Equal((5, 9), (edited.Sight, edited.Mount));

        Assert.True(SceneCodec.TryRespawnSceneInstance(world, root));
        Assert.Equal(edited, Squad());
    }

    // Overrides that make a Scene Instance, and a member two levels inside it with the value its own Scene gives it.
    public static TheoryData<string, string, string, int> MembersOfMadeInstances => new()
    {
        { "added", "shop.scene", "squad/gun/mount", 5 },
        { "added in a nested instance", "soldier.scene", "gun/turret/shop/counter", 50 },
        { "turned into one", "soldier.scene", "sight/shop/counter", 50 },
    };

    private static SceneOverrideSet Making(string how) => new(
        versions: new Dictionary<string, int> { ["icicle.SceneInstance"] = 1 },
        entities: how != "turned into one" ? null : new Dictionary<string, SceneEntityOverride>
        {
            ["sight"] = new(add: new Dictionary<string, JsonNode?>
            {
                ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/zone.scene" },
            }),
        },
        addedEntities: how switch
        {
            "added" => [AddedInstance("squad", null, "soldier.scene")],
            "added in a nested instance" => [AddedInstance("turret", "gun/mount", "zone.scene")],
            _ => null,
        });

    private static async Task<Entity> EditMemberAsync(App app, string path)
    {
        var member = app.World.FindBySceneId($"root/{path}")!.Value;
        await new ProtocolClient(app.Inspection!.CreateHandler()).ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = "mutate",
            ["entity"] = member.Raw,
            ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 9 } },
        }));
        return member;
    }

    [Theory]
    [MemberData(nameof(MembersOfMadeInstances))]
    public async Task RevertingAMemberOfAnInstanceTheOverridesMakeRestoresItsScenesValue(string how, string scene, string path, int inScene)
    {
        await using var app = await StartAppAsync();
        SpawnInstance(app, "root", scene, Making(how));
        var before = WorldHasher.Compute(app.World).Hash;
        var member = await EditMemberAsync(app, path);

        Assert.True(SceneOverrides.Revert(app.World, member, null, "game.Armor", null).Changed);

        Assert.Equal(inScene, (int)app.World.Get(member, Armor)!["value"]!);
        Assert.Equal(before, WorldHasher.Compute(app.World).Hash);
    }

    [Theory]
    [MemberData(nameof(MembersOfMadeInstances))]
    public async Task OnlyMissingTargetsInsideAnInstanceTheOverridesMakeAreStale(string how, string scene, string path, int inScene)
    {
        await using var app = await StartAppAsync();
        var making = Making(how);
        var gone = path[..(path.LastIndexOf('/') + 1)] + "gone";
        var root = SpawnInstance(app, "root", scene, new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1, ["icicle.SceneInstance"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>(making.Entities) { [path] = SetArmor(inScene + 1), [gone] = SetArmor(1) },
            addedEntities: making.AddedEntities));

        Assert.Equal(inScene + 1, (int)app.World.Get(app.World.FindBySceneId($"root/{path}")!.Value, Armor)!["value"]!);
        Assert.Equal([gone], SceneOverrides.Inspect(app.World, root).StaleTargets);
    }

    [Theory]
    [MemberData(nameof(MembersOfMadeInstances))]
    public async Task AMemberOfAnInstanceTheOverridesMakeCanBeRemoved(string how, string scene, string path, int inScene)
    {
        await using var app = await StartAppAsync();
        var root = SpawnInstance(app, "root", scene, Making(how));
        Assert.Equal(inScene, (int)app.World.Get(app.World.FindBySceneId($"root/{path}")!.Value, Armor)!["value"]!);

        SceneOverrides.SetStructural(app.World, root, new SceneOverrides.StructuralEdit(RemoveEntity: path));

        Assert.NotNull(app.World.FindBySceneId($"root/{path[..path.LastIndexOf('/')]}"));
        Assert.Null(app.World.FindBySceneId($"root/{path}"));
        Assert.Empty(SceneOverrides.Inspect(app.World, root).StaleTargets);
    }

    [Theory]
    [MemberData(nameof(MembersOfMadeInstances))]
    public async Task AnEditInsideAnInstanceTheOverridesMakeStaysOnTheInstancesNestedInIt(string how, string scene, string path, int inScene)
    {
        await using var app = await StartAppAsync();
        var root = SpawnInstance(app, "root", scene, Making(how));
        var member = await EditMemberAsync(app, path);
        Assert.NotEqual(inScene, (int)app.World.Get(member, Armor)!["value"]!);

        string? NestedOverrides() => app.World.GetObject<SceneOverrideSet>(
            app.World.FindBySceneId($"root/{path[..path.LastIndexOf('/')]}")!.Value, SceneComponents.SceneOverrides)?.ToJson().ToJsonString();
        var edited = NestedOverrides();
        Assert.Contains("\"value\":9", edited);

        Assert.True(SceneCodec.TryRespawnSceneInstance(app.World, root));
        Assert.Equal(edited, NestedOverrides());
    }

    [Fact]
    public async Task AnAddedInstanceLandingInABrokenSceneDoesNotBlockOwnersOfPathsItCannotOwn()
    {
        using var f = new Fixture();
        var paths = await f.MapAsync("holder.scene", new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["icicle.SceneInstance"] = 1 },
            addedEntities: [new SceneAddedEntity("far", "door/frame", new JsonObject { ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/shop.scene" } })]));

        Assert.Empty(paths.OwnersOf("wall/x"));
        Assert.False(paths.IsAtOrUnder("wall/x", "wall"));
        Assert.Throws<SceneError>(() => paths.Added(0));
    }

    [Fact]
    public async Task RevertingAnInstanceNeverReadsASiblingsSceneAndLeavesTheSiblingsEntries()
    {
        await using var app = await StartAppAsync();
        var root = SpawnInstance(app, "root", "broken_sibling.scene", new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride> { ["zone/floor"] = SetArmor(99), ["zone/shop/counter"] = SetArmor(1) }));
        var floor = app.World.FindBySceneId("root/zone/floor")!.Value;
        Assert.Equal(99, (int)app.World.Get(floor, Armor)!["value"]!);

        var revert = SceneOverrides.Revert(app.World, root, "zone", null, null);

        Assert.True(revert.Changed);
        Assert.Equal(["zone/shop/counter"], revert.Overrides.Entities.Keys);
        Assert.Equal(10, (int)app.World.Get(floor, Armor)!["value"]!);
        // "zone" spawns with only its own part of the root's overrides.
        Assert.Null(app.World.GetObject<SceneOverrideSet>(app.World.FindBySceneId("root/zone")!.Value, SceneComponents.SceneOverrides));
    }
}
