using System.Text.Json.Nodes;
using Icicle.Core;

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

    // Two top-level Scene Instances whose ids nest: "zone" and "zone/shop".
    private const string CompoundToml = """
        id = "pm10000005"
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

    // "door" points at a Scene that fails to load; "gate" carries Scene Overrides that are not a valid set.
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

    private static readonly ComponentDefinition Armor = ComponentDefinition.Define(
        "game.Armor",
        ComponentSchema.Create(("value", FieldSchema.I32.Default(10))));

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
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
            });
            var registry = App.Assemble([new PluginDefinition("game.scenePaths", register: [Armor, src])]).Registry;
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
}
