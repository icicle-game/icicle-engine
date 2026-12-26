using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class SceneSpawnTests
{
    private const string BaseToml = """
        id = "ss10000001"
        format = "icicle.scene@1"

        [components]
        "game.Armor" = 1

        [[entities]]
        id = "body"

        [entities.components."game.Armor"]
        value = 10
        """;

    private const string VariantToml = """
        id = "ss10000002"
        format = "icicle.scene@1"
        base = "icicle.scene:assets/base.scene"

        [overrides.versions]
        "game.Armor" = 1

        [overrides.entities.body.set."game.Armor"]
        value = 20
        """;

    private const string VariantOfVariantToml = """
        id = "ss10000003"
        format = "icicle.scene@1"
        base = "icicle.scene:assets/variant.scene"
        """;

    private const string InnerToml = """
        id = "ss10000004"
        format = "icicle.scene@1"

        [components]
        "game.Armor" = 1

        [[entities]]
        id = "prop"

        [entities.components."game.Armor"]
        value = 1
        """;

    private const string OuterToml = """
        id = "ss10000005"
        format = "icicle.scene@1"

        [components]
        "icicle.SceneInstance" = 1

        [[entities]]
        id = "sub"

        [entities.components."icicle.SceneInstance"]
        scene = "icicle.scene:assets/inner.scene"
        """;

    private static readonly ComponentDefinition Armor = ComponentDefinition.Define(
        "game.Armor",
        ComponentSchema.Create(("value", FieldSchema.I32)));

    private static readonly AssetKindDefinition Material = AssetKindDefinition.DefineSync(
        "game.material",
        static (bytes, _) => JsonNode.Parse(Encoding.UTF8.GetString(bytes))!.AsObject(),
        extensions: [".material"]);

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
            {
                ["assets/base.scene"] = BaseToml,
                ["assets/variant.scene"] = VariantToml,
                ["assets/variant2.scene"] = VariantOfVariantToml,
                ["assets/inner.scene"] = InnerToml,
                ["assets/outer.scene"] = OuterToml,
                ["assets/paint.material"] = """{"color": "blue"}""",
            });
            var registry = App.Assemble([new PluginDefinition("game.sceneSpawn", requires: [WorldStreamingPlugin.Instance], register: [Armor, Material, src])]).Registry;
            World = new World(registry);
            Assets = new AssetStore(registry);
            World.InsertObjectResource(AssetStore.Resource, Assets);
        }

        public World World { get; }
        public AssetStore Assets { get; }

        public async Task<uint> LoadAsync(string reference)
        {
            var handle = Assets.Load(reference);
            await Assets.SettledAsync();
            Assets.ApplyPending();
            Assert.Equal(AssetState.Ready, Assets.GetState(new AssetHandle(handle)));
            return handle;
        }

        public Entity Instance(uint scene, Entity? parent = null) => parent is { } p
            ? World.Spawn(SceneComponents.SceneInstance.Init(("scene", scene)), CoreComponents.ChildOf.Init(("parent", p)))
            : World.Spawn(SceneComponents.SceneInstance.Init(("scene", scene)));

        public void Dispose()
        {
            World.Dispose();
            Assets.Dispose();
        }
    }

    private static Dictionary<string, object?> Event(uint asset, string kind) => new() { ["asset"] = asset, ["event"] = kind };

    [Fact]
    public async Task ResolvePlansAVariantWithInstanceOverridesUnderItsOwner()
    {
        using var f = new Fixture();
        var baseScene = await f.LoadAsync("icicle.scene:assets/base.scene");
        var variant = await f.LoadAsync("icicle.scene:assets/variant.scene");
        var owner = f.Instance(variant);
        var overrides = SceneOverrideSet.FromJson(JsonNode.Parse("""
            { "versions": { "game.Armor": 1 }, "entities": { "body": { "set": { "game.Armor": { "value": 30 } } } } }
            """), "overrides");

        var resolved = SceneSpawn.Resolve(f.World, variant, overrides, owner);

        Assert.Equal(SceneSpawnStatus.Ready, resolved.Status);
        Assert.Equal(owner, resolved.Plan!.Under);
        var body = Assert.Single(resolved.Plan.Entities);
        Assert.Equal("body", body.LocalId);
        var armor = Assert.Single(body.Now, static c => ReferenceEquals(c.Component, Armor));
        Assert.Equal(30, armor.Decoded!["value"]);
        Assert.Equal([baseScene, variant], resolved.VariantChain!.Order());
    }

    [Fact]
    public async Task ResolveWaitsWhileAVariantBaseIsStillLoadingAndThenFailsClosedWhenItFails()
    {
        using var f = new Fixture();
        var variant = f.Assets.Create("icicle.scene:assets/orphan.scene", JsonNode.Parse("""
            { "format": "icicle.scene@1", "base": "icicle.scene:assets/missing.scene" }
            """)!.AsObject());
        f.Assets.ApplyPending();
        var owner = f.Instance(variant);

        Assert.Equal(SceneSpawnStatus.NotReady, SceneSpawn.Resolve(f.World, variant, null, owner).Status);

        await f.Assets.SettledAsync();
        f.Assets.ApplyPending();
        var error = Assert.Throws<SceneError>(() => SceneSpawn.Resolve(f.World, variant, null, owner));
        Assert.Equal("base", error.Path);
    }

    [Fact]
    public async Task ResolveRefusesAnOwnerInsideAnInstanceOfTheSameScene()
    {
        using var f = new Fixture();
        var inner = await f.LoadAsync("icicle.scene:assets/inner.scene");
        var outer = f.Instance(inner);
        var nested = f.Instance(inner, parent: outer);

        Assert.Equal(SceneSpawnStatus.InsideSameScene, SceneSpawn.Resolve(f.World, inner, null, nested).Status);
        Assert.Equal(SceneSpawnStatus.Ready, SceneSpawn.Resolve(f.World, inner, null, outer).Status);
    }

    [Fact]
    public async Task ResolveFailsClosedWhenAnAncestorSceneHasAMalformedBase()
    {
        using var f = new Fixture();
        var inner = await f.LoadAsync("icicle.scene:assets/inner.scene");
        var broken = f.Assets.Create("icicle.scene:assets/broken.scene", JsonNode.Parse("""
            { "format": "icicle.scene@1", "base": "no-kind-here" }
            """)!.AsObject());
        f.Assets.ApplyPending();
        var outer = f.Instance(broken);
        var nested = f.Instance(inner, parent: outer);

        var error = Assert.Throws<SceneError>(() => SceneSpawn.Resolve(f.World, inner, null, nested));
        Assert.Equal("base", error.Path);
    }

    [Fact]
    public async Task ResolveRefusesAVariantWhoseBaseIsAnAncestorScene()
    {
        using var f = new Fixture();
        var baseScene = await f.LoadAsync("icicle.scene:assets/base.scene");
        var variant = await f.LoadAsync("icicle.scene:assets/variant.scene");
        var outer = f.Instance(baseScene);
        var nested = f.Instance(variant, parent: outer);

        Assert.Equal(SceneSpawnStatus.AncestorInVariantChain, SceneSpawn.Resolve(f.World, variant, null, nested).Status);
    }

    [Fact]
    public async Task ResolveRefusesTheScenesOfAnActiveSubSceneAboveTheOwner()
    {
        using var f = new Fixture();
        var baseScene = await f.LoadAsync("icicle.scene:assets/base.scene");
        var variant = await f.LoadAsync("icicle.scene:assets/variant.scene");
        var inner = await f.LoadAsync("icicle.scene:assets/inner.scene");
        var streaming = new WorldStreamingRuntime();
        f.World.InsertObjectResource(WorldStreamingResources.Runtime, streaming);
        var zone = f.World.Spawn(CoreComponents.SceneId.Init("zone"));
        var subScene = streaming.Tracked[zone] = new SubSceneLifecycle();
        var owner = f.Instance(inner, parent: zone);
        SceneSpawnStatus StatusOf(uint scene) => SceneSpawn.Resolve(f.World, scene, null, owner).Status;

        Assert.Equal(SceneSpawnStatus.Ready, StatusOf(baseScene));

        subScene.BeginLoad("icicle.scene:assets/base.scene", baseScene, cascadeRelease: true);
        Assert.Equal(SceneSpawnStatus.InsideSameScene, StatusOf(baseScene));
        Assert.Equal(SceneSpawnStatus.AncestorInVariantChain, StatusOf(variant));
        Assert.Equal(SceneSpawnStatus.Ready, StatusOf(inner));
    }

    [Fact]
    public async Task ResolveWithoutAnOwnerPlansALevelWithLocalIds()
    {
        using var f = new Fixture();
        var baseScene = await f.LoadAsync("icicle.scene:assets/base.scene");

        var resolved = SceneSpawn.Resolve(f.World, baseScene, null, owner: null);

        Assert.Equal(SceneSpawnStatus.Ready, resolved.Status);
        Assert.Null(resolved.Plan!.Under);
        Assert.DoesNotContain(resolved.Plan.Entities[0].Now, static c => ReferenceEquals(c.Component, CoreComponents.SceneId));
    }

    [Fact]
    public async Task RenewedFollowsVariantBasesButNotNestedInstancesOrOtherAssetKinds()
    {
        using var f = new Fixture();
        var baseScene = await f.LoadAsync("icicle.scene:assets/base.scene");
        var variant = await f.LoadAsync("icicle.scene:assets/variant.scene");
        var variant2 = await f.LoadAsync("icicle.scene:assets/variant2.scene");
        var inner = await f.LoadAsync("icicle.scene:assets/inner.scene");
        _ = await f.LoadAsync("icicle.scene:assets/outer.scene");
        var paint = await f.LoadAsync("game.material:assets/paint.material");

        Assert.Null(SceneSpawn.Renewed(f.Assets, [Event(paint, "reloaded")]));
        Assert.Null(SceneSpawn.Renewed(f.Assets, [Event(baseScene, "released")]));
        Assert.Equal([inner], SceneSpawn.Renewed(f.Assets, [Event(inner, "reloaded")])!.Order());
        Assert.Equal([baseScene, variant, variant2], SceneSpawn.Renewed(f.Assets, [Event(baseScene, "reloaded")])!.Order());
        Assert.Equal([variant, variant2], SceneSpawn.Renewed(f.Assets, [Event(variant, "loaded")])!.Order());
    }

    [Fact]
    public async Task ARespawnThatIsRefusedTakesTheOldSubtreeAway()
    {
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = "id = \"sr10000001\"\nformat = \"icicle.scene@1\"\n\n[[entities]]\nid = \"hull\"\n",
        });
        await using var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("game.refused", register: [source])], Mode: AppMode.Edit));
        await app.StartAsync();
        var scene = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        Entity Instance(string id) => app.World.Spawn(CoreComponents.SceneId.Init(id), SceneComponents.SceneInstance.Init(("scene", scene)));
        var outer = Instance("outer");
        var moved = Instance("moved");
        app.Step(1.0 / 60.0);
        Assert.Single(app.World.Children(moved));

        // Inside an instance of its own Scene it may not spawn.
        app.World.Insert(moved, CoreComponents.ChildOf.Init(("parent", outer)));
        SceneOverrides.SetStructural(app.World, moved, new SceneOverrides.StructuralEdit(AddEntity: new SceneAddedEntity("extra")));

        Assert.Equal(0u, (uint)app.World.Get(moved, SceneComponents.SpawnedScene)!["spawn"]!);
        Assert.Empty(app.World.Children(moved));
    }
}
