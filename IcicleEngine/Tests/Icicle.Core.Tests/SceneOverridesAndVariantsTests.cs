using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Xunit;

namespace Icicle.Core.Tests;

public sealed class SceneOverridesAndVariantsTests
{
    private static AssetKindDefinition MakeMaterialKind() =>
        AssetKindDefinition.DefineSync(
            "game.material",
            static (bytes, _) =>
            {
                var text = Encoding.UTF8.GetString(bytes).TrimStart();
                return text.StartsWith('{')
                    ? JsonNode.Parse(text)!.AsObject()
                    : TomlParser.Parse(AssetId.WithoutAssetId(text));
            },
            extensions: [".material"],
            inline: static (obj, _) => (JsonObject)obj.DeepClone());

    private static (
        ComponentDefinition Base,
        ComponentDefinition Health,
        ComponentDefinition Armor,
        ComponentDefinition Tag,
        ComponentDefinition Render,
        ComponentDefinition Link,
        ComponentDefinition DerivedComp,
        ObjectComponentDefinition<object> UnserializableObj) MakeTestComponents()
    {
        var reqBase = ComponentDefinition.Define("game.Base", ComponentSchema.Create(("flag", FieldSchema.U32)));
        var health = ComponentDefinition.Define(
            "game.Health",
            ComponentSchema.Create(
                ("hp", FieldSchema.F32.Default(100f).Bounds(0, 1000)),
                ("maxHp", FieldSchema.F32.Default(100f).Bounds(1, 1000))),
            requires: [reqBase]);
        var armor = ComponentDefinition.Define(
            "game.Armor",
            ComponentSchema.Create(("value", FieldSchema.I32.Default(10))));
        var tag = ComponentDefinition.DefineTag("game.HighlightTag");
        var render = ComponentDefinition.Define(
            "game.Render",
            ComponentSchema.Create(("mat", FieldSchema.AssetRef("game.material"))));
        var link = ComponentDefinition.Define(
            "game.Link",
            ComponentSchema.Create(("target", FieldSchema.EntityRef)));
        var derived = ComponentDefinition.Define(
            "game.DerivedState",
            ComponentSchema.Create(("n", FieldSchema.U32)),
            derived: true);
        var unserializable = ComponentDefinition.DefineObject<object>("game.OpaqueObj");
        return (reqBase, health, armor, tag, render, link, derived, unserializable);
    }

    [Fact]
    public async Task SceneInstanceOverridesSupportAllFiveOperationsAndFailClosedValidation()
    {
        var (reqBase, health, armor, tag, render, link, derived, unserializable) = MakeTestComponents();
        var matKind = MakeMaterialKind();

        var baseSceneToml = """
            id = "b100000001"
            format = "icicle.scene@1"

            [components]
            "icicle.ChildOf" = 1
            "icicle.Transform" = 1
            "game.Health" = 1
            "game.HighlightTag" = 1
            "game.Link" = 1

            [[entities]]
            id = "hull"

            [entities.components."icicle.Transform"]
            translation = [1.0, 2.0, 3.0]

            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0

            [entities.components."game.HighlightTag"]

            [entities.components."game.Link"]
            target = "antenna"

            [[entities]]
            id = "antenna"

            [entities.components."icicle.ChildOf"]
            parent = "hull"

            [entities.components."icicle.Transform"]
            translation = [0.0, 2.0, 0.0]

            [[entities]]
            id = "antenna_tip"

            [entities.components."icicle.ChildOf"]
            parent = "antenna"

            [entities.components."icicle.Transform"]
            translation = [0.0, 1.0, 0.0]
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/tank.scene"] = baseSceneToml,
        });
        var plugin = new PluginDefinition(
            "game.overrides",
            requires: [TransformPlugin.Instance],
            register: [matKind, reqBase, health, armor, tag, render, link, derived, unserializable, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();

        var sceneHandle = app.Assets.Load("icicle.scene:assets/tank.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // Apply all 5 override operations:
        // 1. set: partial field on Health (hp only, preserving maxHp=120) + indexed array patch on default-omitted Transform.scale[0]=3
        // 2. add: game.Armor on hull
        // 3. remove: game.HighlightTag on hull
        // 4. removedEntities: antenna (cascade-removes antenna_tip; hull's Link.target -> Entity.None)
        // 5. addedEntities: shield child under hull
        var overrides = new SceneOverrideSet(
            versions: new Dictionary<string, int>
            {
                ["icicle.Transform"] = 1,
                ["game.Health"] = 1,
                ["game.Armor"] = 1,
            },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["hull"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["game.Health"] = new JsonObject { ["hp"] = 45.0 },
                        ["icicle.Transform"] = new JsonObject
                        {
                            ["scale"] = new JsonObject { ["0"] = 3.0 },
                        },
                    },
                    add: new Dictionary<string, JsonNode?>
                    {
                        ["game.Armor"] = new JsonObject { ["value"] = 25 },
                    },
                    remove: ["game.HighlightTag"]),
            },
            removedEntities: ["antenna"],
            addedEntities:
            [
                new SceneAddedEntity(
                    id: "shield",
                    parent: "hull",
                    components: new JsonObject
                    {
                        ["game.Armor"] = new JsonObject { ["value"] = 50 },
                    }),
            ]);

        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("tank_a"),
            SceneComponents.SceneInstance.Init(("scene", sceneHandle)),
            SceneComponents.SceneOverrides.Init(overrides));

        app.Step(1.0 / 60.0);
        Assert.Equal("ready", SceneCodec.GetSceneInstanceState(app.World, inst)!.State);

        var hull = app.World.FindBySceneId("tank_a/hull");
        Assert.True(hull.HasValue);
        var hullHealth = app.World.Get(hull!.Value, health)!;
        Assert.Equal(45f, (float)hullHealth["hp"]!);
        Assert.Equal(120f, (float)hullHealth["maxHp"]!);
        var hullTf = app.World.Get(hull.Value, CoreComponents.Transform)!;
        Assert.Equal([1f, 2f, 3f], (float[])hullTf["translation"]!);
        Assert.Equal([3f, 1f, 1f], (float[])hullTf["scale"]!);
        Assert.Equal(25, (int)app.World.Get(hull.Value, armor)!["value"]!);
        Assert.Null(app.World.Get(hull.Value, tag));
        Assert.Equal(Entity.None, (Entity)app.World.Get(hull.Value, link)!["target"]!);

        // Cascade removed antenna and antenna_tip.
        Assert.Null(app.World.FindBySceneId("tank_a/antenna"));
        Assert.Null(app.World.FindBySceneId("tank_a/antenna_tip"));

        // Added entity exists and is parented under hull.
        var shield = app.World.FindBySceneId("tank_a/shield");
        Assert.True(shield.HasValue);
        Assert.Equal(hull.Value, (Entity)app.World.Get(shield!.Value, CoreComponents.ChildOf)!["parent"]!);
        Assert.Equal(50, (int)app.World.Get(shield.Value, armor)!["value"]!);

        // Fail-closed validation checks directly via SceneOverrides.ApplyToDocument:
        var baseDoc = SceneCodec.ParseRaw(baseSceneToml);

        // 1. Removing a component required by a kept component fails closed.
        var badRemoveReq = new SceneOverrideSet(
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["hull"] = new SceneEntityOverride(remove: ["game.Base"]),
            });
        Assert.Throws<SceneError>(() => SceneOverrides.ApplyToDocument(app.World, baseDoc, badRemoveReq));

        // 2. Transient ~0 path fails closed.
        var badTempPath = new SceneOverrideSet(
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["~0"] = new SceneEntityOverride(remove: ["game.HighlightTag"]),
            });
        Assert.Throws<SceneError>(() => SceneOverrides.ApplyToDocument(app.World, baseDoc, badTempPath));

        // 3. Forbidden components (ChildOf, SceneId, derived, unserializable object) fail closed.
        foreach (var forbiddenId in new[] { CoreComponents.ChildOf.Id, CoreComponents.SceneId.Id, derived.Id, unserializable.Id })
        {
            var badSet = new SceneOverrideSet(
                versions: new Dictionary<string, int> { [forbiddenId] = 1 },
                entities: new Dictionary<string, SceneEntityOverride>
                {
                    ["hull"] = new SceneEntityOverride(add: new Dictionary<string, JsonNode?> { [forbiddenId] = new JsonObject() }),
                });
            Assert.Throws<SceneError>(() => SceneOverrides.ApplyToDocument(app.World, baseDoc, badSet));
        }

        // 4. addedEntities duplicate Id fails closed.
        var dupAdded = new SceneOverrideSet(
            addedEntities: [new SceneAddedEntity("hull", parent: null, components: new JsonObject())]);
        Assert.Throws<SceneError>(() => SceneOverrides.ApplyToDocument(app.World, baseDoc, dupAdded));

        // 5. addedEntities missing parent fails closed.
        var missingParentAdded = new SceneOverrideSet(
            addedEntities: [new SceneAddedEntity("extra", parent: "does_not_exist", components: new JsonObject())]);
        Assert.Throws<SceneError>(() => SceneOverrides.ApplyToDocument(app.World, baseDoc, missingParentAdded));

        // 6. addedEntities parented under removed entity fails closed.
        var removedParentAdded = new SceneOverrideSet(
            removedEntities: ["antenna"],
            addedEntities: [new SceneAddedEntity("extra", parent: "antenna_tip", components: new JsonObject())]);
        Assert.Throws<SceneError>(() => SceneOverrides.ApplyToDocument(app.World, baseDoc, removedParentAdded));

        // 7. addedEntities parent cycle fails closed.
        var cyclicAdded = new SceneOverrideSet(
            addedEntities:
            [
                new SceneAddedEntity("a", parent: "b", components: new JsonObject()),
                new SceneAddedEntity("b", parent: "a", components: new JsonObject()),
            ]);
        Assert.Throws<SceneError>(() => SceneOverrides.ApplyToDocument(app.World, baseDoc, cyclicAdded));
    }

    [Fact]
    public async Task NestedSceneInstanceOverridesFoldOuterIntoInnerWithOuterWinsPrecedence()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();
        var matKind = MakeMaterialKind();

        var turretToml = """
            id = "t100000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "barrel"

            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0
            """;

        var tankToml = """
            id = "k100000001"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1
            "icicle.SceneOverrides" = 1

            [[entities]]
            id = "turret"

            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:t100000001"

            [entities.components."icicle.SceneOverrides".versions]
            "game.Health" = 1

            [entities.components."icicle.SceneOverrides".entities.barrel.set."game.Health"]
            hp = 75.0
            maxHp = 150.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/turret.scene"] = turretToml,
            ["assets/tank.scene"] = tankToml,
        });
        var plugin = new PluginDefinition("game.nested", register: [matKind, reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();

        var tankHandle = app.Assets.Load("icicle.scene:assets/tank.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // Outer override on "turret/barrel" overrides hp -> 90 (outer wins over inner's 75),
        // while keeping inner's maxHp = 150 and adding game.Armor = 42!
        var outerOv = new SceneOverrideSet(
            versions: new Dictionary<string, int>
            {
                ["game.Health"] = 1,
                ["game.Armor"] = 1,
            },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["turret/barrel"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["game.Health"] = new JsonObject { ["hp"] = 90.0 },
                    },
                    add: new Dictionary<string, JsonNode?>
                    {
                        ["game.Armor"] = new JsonObject { ["value"] = 42 },
                    }),
            });

        var tank = app.World.Spawn(
            CoreComponents.SceneId.Init("boss"),
            SceneComponents.SceneInstance.Init(("scene", tankHandle)),
            SceneComponents.SceneOverrides.Init(outerOv));

        // Step 1 spawns turret, Step 2 spawns turret's barrel with folded overrides.
        app.Step(1.0 / 60.0);
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        Assert.Equal("ready", SceneCodec.GetSceneInstanceState(app.World, tank)!.State);
        var barrel = app.World.FindBySceneId("boss/turret/barrel");
        Assert.True(barrel.HasValue);

        var bh = app.World.Get(barrel!.Value, health)!;
        Assert.Equal(90f, (float)bh["hp"]!);
        Assert.Equal(150f, (float)bh["maxHp"]!);
        Assert.Equal(42, (int)app.World.Get(barrel.Value, armor)!["value"]!);
    }

    [Fact]
    public async Task SceneOverridesSaveLoadTomlRoundTripAssetPreloadingAndCanonicalWorldHash()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();
        var matKind = MakeMaterialKind();

        var redMat = """
            id = "m100000001"
            color = "red"
            """;
        var blueMat = """
            id = "m100000002"
            color = "blue"
            """;
        var baseSceneToml = """
            id = "s100000001"
            format = "icicle.scene@1"

            [components]
            "game.Render" = 1

            [[entities]]
            id = "mesh"

            [entities.components."game.Render"]
            mat = "game.material:assets/red.material"
            """;

        var worldSceneWithPathRef = """
            id = "w100000001"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1
            "icicle.SceneOverrides" = 1

            [[entities]]
            id = "prop"

            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/base.scene"

            [entities.components."icicle.SceneOverrides".versions]
            "game.Render" = 1

            [entities.components."icicle.SceneOverrides".entities.mesh.set."game.Render"]
            mat = "game.material:assets/blue.material"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/red.material"] = redMat,
            ["assets/blue.material"] = blueMat,
            ["assets/base.scene"] = baseSceneToml,
            ["assets/world.scene"] = worldSceneWithPathRef,
        });
        var plugin = new PluginDefinition("game.rt", register: [matKind, reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();

        // Assign Asset Ids to verify clean indexing and path-vs-id canonicalization.
        var assigned = await AssetAssigner.AssignIdsAsync(app.Assets);
        Assert.Empty(assigned.Problems);
        Assert.Equal("m100000002", app.Assets.Index.IdOf("assets/blue.material"));

        var worldHandle = app.Assets.Load("icicle.scene:assets/world.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // Preloading scanned icicle.SceneOverrides and added blue.material to world.scene DependsOn!
        var blueHandle = app.Assets.Lookup("game.material:assets/blue.material");
        Assert.True(blueHandle.HasValue);
        Assert.Contains(blueHandle!.Value, app.Assets.DependsOn(worldHandle));

        // Load world scene via path-ref overrides, check TOML save/load round-trip and WorldHash.
        var baseHandle = app.Assets.Load("icicle.scene:s100000001");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var prop = app.World.Spawn(
            CoreComponents.SceneId.Init("prop"),
            SceneComponents.SceneInstance.Init(("scene", baseHandle)));
        app.Step(1.0 / 60.0);
        var hashWithoutOverrides = WorldHasher.Compute(app.World).Hash;

        // Apply override using path ref for scene + blue.material
        var ovPath = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Render"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["mesh"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["game.Render"] = new JsonObject { ["mat"] = "game.material:assets/blue.material" },
                    }),
            });
        app.World.Insert(prop, SceneComponents.SceneOverrides.Init(ovPath));
        app.Step(1.0 / 60.0);

        var meshEnt = app.World.FindBySceneId("prop/mesh");
        Assert.True(meshEnt.HasValue);
        Assert.Equal(blueHandle.Value, (uint)app.World.Get(meshEnt!.Value, render)!["mat"]!);

        // SaveScene -> TOML -> ParseScene -> LoadScene(Replace) preserves WorldHash identically!
        var hashWithOverrides = WorldHasher.Compute(app.World).Hash;
        Assert.NotEqual(hashWithoutOverrides, hashWithOverrides);

        var saved = SceneCodec.SaveScene(app.World);
        var toml = SceneCodec.SceneText(saved.Scene, app.Registry);
        Assert.Contains("icicle.SceneOverrides", toml, StringComparison.Ordinal);

        var reparsed = SceneCodec.ParseScene(toml);
        SceneCodec.LoadScene(app.World, reparsed, SceneLoadMode.Replace);
        app.Assets.ApplyPending();
        Assert.Equal(hashWithOverrides, WorldHasher.Compute(app.World).Hash);

        // Removing overrides restores exact original WorldHash!
        var reloadedProp = app.World.FindBySceneId("prop")!.Value;
        app.World.Remove(reloadedProp, SceneComponents.SceneOverrides);
        Assert.Equal(hashWithoutOverrides, WorldHasher.Compute(app.World).Hash);

        // Path-vs-ID invariance for SceneOverrides AssetRef (material by path vs material by Asset Id):
        var ovByPath = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Render"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["mesh"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["game.Render"] = new JsonObject { ["mat"] = "game.material:assets/blue.material" },
                    }),
            });
        var ovById = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Render"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["mesh"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["game.Render"] = new JsonObject { ["mat"] = "game.material:m100000002" },
                    }),
            });
        app.World.Insert(reloadedProp, SceneComponents.SceneOverrides.Init(ovByPath));
        var hashPath = WorldHasher.Compute(app.World).Hash;
        app.World.Insert(reloadedProp, SceneComponents.SceneOverrides.Init(ovById));
        var hashId = WorldHasher.Compute(app.World).Hash;
        Assert.Equal(hashPath, hashId);
    }

    [Fact]
    public async Task SpawnSceneInstancesWithOverridesAllocatesNothingPerInstanceInSteadyState()
    {
        var tag = ComponentDefinition.Define("game.Prop", ComponentSchema.Create(("v", FieldSchema.U32)));
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = """
                id = "q123456789"
                format = "icicle.scene@1"

                [components]
                "game.Prop" = 1

                [[entities]]
                id = "inner"

                [entities.components."game.Prop"]
                v = 1
                """,
        });
        var plugin = new PluginDefinition("game.alloc", register: [tag, src]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin], ExecutorMode: ExecutorMode.Single, Profile: false));
        await app.StartAsync();

        var prefab = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        for (var i = 0; i < 8; i++) app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(prefab)));

        long StepAlloc() => Allocations.Measure(() => app.Step(1.0 / 60.0));

        var withoutInstances = StepAlloc();
        for (var i = 0; i < 1000; i++)
        {
            var ov = new SceneOverrideSet(
                versions: new Dictionary<string, int> { ["game.Prop"] = 1 },
                entities: new Dictionary<string, SceneEntityOverride>
                {
                    ["inner"] = new SceneEntityOverride(
                        set: new Dictionary<string, JsonNode?>
                        {
                            ["game.Prop"] = new JsonObject { ["v"] = (i % 17) + 2 },
                        }),
                });
            app.World.Spawn(
                SceneComponents.SceneInstance.Init(("scene", prefab)),
                SceneComponents.SceneOverrides.Init(ov));
        }

        for (var i = 0; i < 8; i++) app.Step(1.0 / 60.0);
        Assert.Equal(1000, app.World.Archetypes.Where(a => a.Has(tag)).Sum(a => a.Chunks.Sum(c => c.Length)));

        var withOverrides = StepAlloc();
        Assert.True(
            withOverrides - withoutInstances < 1024,
            $"Step allocated {withOverrides} bytes with 1000 settled overridden Scene Instances vs {withoutInstances} without.");
    }

    [Fact]
    public async Task SceneVariantSupportsMultiLevelInheritanceOuterWinsEntitiesResourcesAndTomlRoundTrip()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();
        var configRes = ResourceDefinition.Define(
            "game.Config",
            ComponentSchema.Create(
                ("difficulty", FieldSchema.I32.Default(1)),
                ("scoreMul", FieldSchema.I32.Default(10))),
            state: true);

        var baseToml = """
            id = "v100000001"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "game.Health" = 1

            [resourceVersions]
            "game.Config" = 1

            [resources."game.Config"]
            difficulty = 1
            scoreMul = 10

            [[entities]]
            id = "hull"

            [entities.components."icicle.Transform"]
            translation = [1.0, 0.0, 0.0]

            [entities.components."game.Health"]
            hp = 100.0
            maxHp = 100.0
            """;

        var armoredToml = """
            id = "v100000002"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/base.scene"

            [components]
            "icicle.ChildOf" = 1
            "game.Armor" = 1

            [resourceVersions]
            "game.Config" = 1

            [resources."game.Config"]
            difficulty = 2

            [overrides.versions]
            "game.Health" = 1
            "game.Armor" = 1

            [overrides.entities.hull.set."game.Health"]
            hp = 200.0
            maxHp = 200.0

            [overrides.entities.hull.add."game.Armor"]
            value = 30

            [[entities]]
            id = "emblem"

            [entities.components."icicle.ChildOf"]
            parent = "hull"

            [entities.components."game.Armor"]
            value = 5
            """;

        var bossToml = """
            id = "v100000003"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/armored.scene"

            [overrides.versions]
            "game.Health" = 1
            "game.Armor" = 1

            [overrides.entities.hull.set."game.Health"]
            hp = 500.0

            [overrides.entities.emblem.set."game.Armor"]
            value = 99
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/base.scene"] = baseToml,
            ["assets/armored.scene"] = armoredToml,
            ["assets/boss.scene"] = bossToml,
        });
        var plugin = new PluginDefinition(
            "game.variants",
            requires: [TransformPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, configRes, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();

        // Preloading loads transitive base chain (boss -> armored -> base).
        var bossHandle = app.Assets.Load("icicle.scene:assets/boss.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(bossHandle)));
        var bossDoc = SceneCodec.ParseScene(bossToml);
        Assert.Equal("icicle.scene:assets/armored.scene", bossDoc.Base);
        Assert.NotNull(bossDoc.Overrides);
        Assert.False(bossDoc.Overrides!.IsEmpty);

        // TOML round-trip of Variant SceneDocument preserves base and overrides.
        var emittedBoss = SceneCodec.SceneText(bossDoc, app.Registry);
        var reparsedBoss = SceneCodec.ParseScene(emittedBoss);
        Assert.Equal(bossDoc.Base, reparsedBoss.Base);
        Assert.Equal(bossDoc.Overrides.ContentHash, reparsedBoss.Overrides!.ContentHash);

        // Direct LoadScene resolves 2-level Variant inheritance + entities + merged resources.
        SceneCodec.LoadScene(app.World, reparsedBoss, SceneLoadMode.Replace);
        var hull = app.World.FindBySceneId("hull");
        var emblem = app.World.FindBySceneId("emblem");
        Assert.True(hull.HasValue);
        Assert.True(emblem.HasValue);
        Assert.Equal(500f, (float)app.World.Get(hull!.Value, health)!["hp"]!);
        Assert.Equal(200f, (float)app.World.Get(hull.Value, health)!["maxHp"]!);
        Assert.Equal(30, (int)app.World.Get(hull.Value, armor)!["value"]!);
        Assert.Equal(hull.Value, (Entity)app.World.Get(emblem!.Value, CoreComponents.ChildOf)!["parent"]!);
        Assert.Equal(99, (int)app.World.Get(emblem.Value, armor)!["value"]!);

        var cfg = app.World.GetResource(configRes)!;
        Assert.Equal(2, (int)cfg["difficulty"]!);
        Assert.Equal(10, (int)cfg["scoreMul"]!);

        // Spawning boss.scene via SceneInstance also resolves the full variant chain.
        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("boss_inst"),
            SceneComponents.SceneInstance.Init(("scene", bossHandle)));
        app.Step(1.0 / 60.0);
        Assert.Equal("ready", SceneCodec.GetSceneInstanceState(app.World, inst)!.State);
        var instHull = app.World.FindBySceneId("boss_inst/hull");
        Assert.True(instHull.HasValue);
        Assert.Equal(500f, (float)app.World.Get(instHull!.Value, health)!["hp"]!);
        Assert.Equal(200f, (float)app.World.Get(instHull.Value, health)!["maxHp"]!);
    }

    [Fact]
    public async Task SceneVariantCycleDetectionFailsClosedForSelfAndMutualCycles()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        var selfToml = """
            id = "c100000001"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/self.scene"
            """;
        var cycleAToml = """
            id = "c100000002"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/cycle_b.scene"
            """;
        var cycleBToml = """
            id = "c100000003"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/cycle_a.scene"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/self.scene"] = selfToml,
            ["assets/cycle_a.scene"] = cycleAToml,
            ["assets/cycle_b.scene"] = cycleBToml,
        });
        var plugin = new PluginDefinition("game.cycles", register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();

        var selfHandle = app.Assets.Load("icicle.scene:assets/self.scene");
        var cycleAHandle = app.Assets.Load("icicle.scene:assets/cycle_a.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // Direct ResolveSceneDocument & LoadScene fail closed on self-cycle and A <-> B cycle.
        var selfErr = Assert.Throws<SceneError>(() =>
            SceneCodec.ResolveSceneDocument(app.World, SceneCodec.ParseRaw(selfToml), selfHandle));
        Assert.Equal("base", selfErr.Path);
        Assert.Contains("cycle", selfErr.Reason, StringComparison.OrdinalIgnoreCase);

        var mutualErr = Assert.Throws<SceneError>(() =>
            SceneCodec.LoadScene(app.World, SceneCodec.ParseRaw(cycleAToml), SceneLoadMode.Additive));
        Assert.Equal("base", mutualErr.Path);
        Assert.Contains("cycle", mutualErr.Reason, StringComparison.OrdinalIgnoreCase);

        // SceneInstances pointing at cyclic variants fail closed to "unavailable".
        var instSelf = app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", selfHandle)));
        var instMutual = app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", cycleAHandle)));
        app.Step(1.0 / 60.0);

        Assert.Equal("unavailable", SceneCodec.GetSceneInstanceState(app.World, instSelf)!.State);
        Assert.Equal("unavailable", SceneCodec.GetSceneInstanceState(app.World, instMutual)!.State);
        Assert.Empty(app.World.Children(instSelf));
        Assert.Empty(app.World.Children(instMutual));
    }

    [Fact]
    public async Task SceneVariantHotReloadPropagatesBaseSceneEditsToVariantInstancesPreservingInstanceOverrides()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        var baseTomlV1 = """
            id = "h100000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"

            [entities.components."game.Health"]
            hp = 100.0
            maxHp = 100.0
            """;

        var variantToml = """
            id = "h100000002"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/base.scene"

            [overrides.versions]
            "game.Health" = 1

            [overrides.entities.hull.set."game.Health"]
            maxHp = 250.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/base.scene"] = baseTomlV1,
            ["assets/variant.scene"] = variantToml,
        });
        var plugin = new PluginDefinition("game.hotreload", register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();

        var variantHandle = app.Assets.Load("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var instOv = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["hull"] = new SceneEntityOverride(
                    add: new Dictionary<string, JsonNode?>
                    {
                        ["game.Armor"] = new JsonObject { ["value"] = 77 },
                    }),
            });

        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("hero_tank"),
            SceneComponents.SceneInstance.Init(("scene", variantHandle)),
            SceneComponents.SceneOverrides.Init(instOv));
        app.Step(1.0 / 60.0);

        var hullBefore = app.World.FindBySceneId("hero_tank/hull")!.Value;
        Assert.Equal(100f, (float)app.World.Get(hullBefore, health)!["hp"]!);
        Assert.Equal(250f, (float)app.World.Get(hullBefore, health)!["maxHp"]!);
        Assert.Equal(77, (int)app.World.Get(hullBefore, armor)!["value"]!);

        // Hot-reload base.scene with updated hp = 180 -> propagates to Variant SceneInstance!
        var baseTomlV2 = baseTomlV1.Replace("hp = 100.0", "hp = 180.0", StringComparison.Ordinal);
        src.SetText("assets/base.scene", baseTomlV2);
        app.Assets.Reload("icicle.scene:assets/base.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var hullAfter = app.World.FindBySceneId("hero_tank/hull")!.Value;
        Assert.Equal(180f, (float)app.World.Get(hullAfter, health)!["hp"]!);
        Assert.Equal(250f, (float)app.World.Get(hullAfter, health)!["maxHp"]!);
        Assert.Equal(77, (int)app.World.Get(hullAfter, armor)!["value"]!);
    }

    [Fact]
    public async Task WorldApplyOnDerivedEntityMutatesInPlaceRecordsMinimalOverridesUndoesAndRollsBack()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        var turretToml = """
            id = "a100000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "barrel"

            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0
            """;

        var tankToml = """
            id = "a100000002"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "icicle.SceneInstance" = 1
            "game.Health" = 1
            "game.HighlightTag" = 1

            [[entities]]
            id = "hull"

            [entities.components."icicle.Transform"]
            translation = [1.0, 2.0, 3.0]

            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0

            [entities.components."game.HighlightTag"]

            [[entities]]
            id = "turret"

            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:a100000001"
            """;

        var tempIdSceneToml = """
            id = "a100000003"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "~0"

            [entities.components."game.Health"]
            hp = 10.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/turret.scene"] = turretToml,
            ["assets/tank.scene"] = tankToml,
            ["assets/temp.scene"] = tempIdSceneToml,
        });
        var plugin = new PluginDefinition(
            "game.applyov",
            requires: [TransformPlugin.Instance, InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var tankHandle = app.Assets.Load("icicle.scene:assets/tank.scene");
        var tempHandle = app.Assets.Load("icicle.scene:assets/temp.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var tank = app.World.Spawn(
            CoreComponents.SceneId.Init("tank"),
            SceneComponents.SceneInstance.Init(("scene", tankHandle)));
        app.Step(1.0 / 60.0);
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var hull = app.World.FindBySceneId("tank/hull")!.Value;
        var barrel = app.World.FindBySceneId("tank/turret/barrel")!.Value;
        var baseHash = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();

        // 1. Mutate hull.Health.hp in-place -> handle preserved across Step, minimal diff recorded on tank.
        var mutRes = (JsonObject)(await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = hull.Raw,
                ["components"] = new JsonObject
                {
                    ["game.Health"] = new JsonObject { ["hp"] = 42.0 },
                },
            })))!;

        Assert.True(app.World.Alive(hull));
        Assert.Equal(42f, (float)app.World.Get(hull, health)!["hp"]!);
        Assert.Equal(120f, (float)app.World.Get(hull, health)!["maxHp"]!);

        var recorded = app.World.GetObject<SceneOverrideSet>(tank, SceneComponents.SceneOverrides);
        Assert.NotNull(recorded);
        Assert.True(recorded!.Entities.TryGetValue("hull", out var hullOv));
        var setHealth = Assert.IsType<JsonObject>(hullOv!.Set["game.Health"]);
        Assert.Single(setHealth); // minimal diff: ONLY hp, not maxHp!
        Assert.Equal(42.0, setHealth["hp"]!.GetValue<double>());

        // Stepping MUST NOT respawn hull (SpawnedScene.overrideHash was synced).
        app.Step(1.0 / 60.0);
        Assert.True(app.World.Alive(hull));
        Assert.Equal(hull, app.World.FindBySceneId("tank/hull")!.Value);

        // Undo via inverse restores original value, removes icicle.SceneOverrides, and restores exact base WorldHash!
        await client.ApplyWorldOpsAsync(mutRes["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.True(app.World.Alive(hull));
        Assert.Equal(80f, (float)app.World.Get(hull, health)!["hp"]!);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(tank, SceneComponents.SceneOverrides));
        Assert.Equal(baseHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());

        // 2. Insert new component + remove base component + 2-level nested mutate on turret/barrel.
        var comboRes = (JsonObject)(await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = hull.Raw,
                ["components"] = new JsonObject
                {
                    ["game.Armor"] = new JsonObject { ["value"] = 33 },
                },
            },
            new JsonObject
            {
                ["op"] = "remove",
                ["entity"] = hull.Raw,
                ["components"] = new JsonArray("game.HighlightTag"),
            },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = barrel.Raw,
                ["components"] = new JsonObject
                {
                    ["game.Health"] = new JsonObject { ["hp"] = 12.0 },
                },
            })))!;

        app.Step(1.0 / 60.0);
        Assert.True(app.World.Alive(hull));
        Assert.True(app.World.Alive(barrel));
        Assert.Equal(33, (int)app.World.Get(hull, armor)!["value"]!);
        Assert.Null(app.World.Get(hull, tag));
        Assert.Equal(12f, (float)app.World.Get(barrel, health)!["hp"]!);

        var comboOv = app.World.GetObject<SceneOverrideSet>(tank, SceneComponents.SceneOverrides)!;
        Assert.True(comboOv.Entities["hull"].Add.ContainsKey("game.Armor"));
        Assert.Contains("game.HighlightTag", comboOv.Entities["hull"].Remove);
        Assert.Equal(12.0, ((JsonObject)comboOv.Entities["turret/barrel"].Set["game.Health"]!)["hp"]!.GetValue<double>());

        // Undo entire batch -> restores exact baseHash and removes icicle.SceneOverrides!
        await client.ApplyWorldOpsAsync(comboRes["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.Null(app.World.GetObject<SceneOverrideSet>(tank, SceneComponents.SceneOverrides));
        Assert.Equal(80f, (float)app.World.Get(hull, health)!["hp"]!);
        Assert.Null(app.World.Get(hull, armor));
        Assert.NotNull(app.World.Get(hull, tag));
        Assert.Equal(50f, (float)app.World.Get(barrel, health)!["hp"]!);
        Assert.Equal(baseHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());

        // 3. Batch failure rolls back both derived entity mutation AND tank's SceneOverrides!
        var conflictErr = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = hull.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 11.0 } },
            },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = hull.Raw,
                ["expect"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 999.0 } },
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 5.0 } },
            })));
        Assert.Equal(IcicleErrorCodes.Conflict, conflictErr.Code);
        Assert.Equal(80f, (float)app.World.Get(hull, health)!["hp"]!);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(tank, SceneComponents.SceneOverrides));
        Assert.Equal(baseHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());

        // 4. Fail-closed checks: removing required component, Forbidden on despawn/reparent/ChildOf/SceneId, transient ~0.
        var reqErr = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "remove",
                ["entity"] = hull.Raw,
                ["components"] = new JsonArray("game.Base"),
            })));
        Assert.Equal(IcicleErrorCodes.InvalidParams, reqErr.Code);
        Assert.NotNull(app.World.Get(hull, reqBase));

        var despawnErr = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject { ["op"] = "despawn", ["entity"] = hull.Raw })));
        Assert.Equal(IcicleErrorCodes.Forbidden, despawnErr.Code);

        var reparentErr = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject { ["op"] = "reparent", ["entity"] = hull.Raw, ["parent"] = null })));
        Assert.Equal(IcicleErrorCodes.Forbidden, reparentErr.Code);

        var sceneIdErr = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = hull.Raw,
                ["components"] = new JsonObject { ["icicle.SceneId"] = "renamed" },
            })));
        Assert.Equal(IcicleErrorCodes.Forbidden, sceneIdErr.Code);

        // Transient ~0 entity in SceneInstance fails closed on mutate.
        var tempInst = app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", tempHandle)));
        app.Step(1.0 / 60.0);
        var tempChild = Assert.Single(app.World.Children(tempInst));
        var tempErr = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = tempChild.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 5.0 } },
            })));
        Assert.Equal(IcicleErrorCodes.InvalidParams, tempErr.Code);
    }

    [Fact]
    public async Task ComponentSnippetPasteOnDerivedEntityRecordsOverridesAndSupportsUndo()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        var propToml = """
            id = "p200000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "body"

            [entities.components."game.Health"]
            hp = 60.0
            maxHp = 100.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = propToml,
        });
        var plugin = new PluginDefinition(
            "game.pasteov",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var donor = app.World.Spawn(
            CoreComponents.SceneId.Init("donor"),
            armor.Init(("value", 88)));
        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", propHandle)));
        app.Step(1.0 / 60.0);

        var body = app.World.FindBySceneId("inst/body")!.Value;
        var baseHash = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();

        var copied = (JsonObject)(await client.CallAsync("scene.copy_components", new JsonObject
        {
            ["entity"] = donor.Raw,
            ["components"] = new JsonArray("game.Armor"),
        }))!;
        var pasted = (JsonObject)(await client.CallAsync("scene.paste_components", new JsonObject
        {
            ["entities"] = new JsonArray(body.Raw),
            ["text"] = copied["text"]!.GetValue<string>(),
        }))!;

        Assert.Equal(88, (int)app.World.Get(body, armor)!["value"]!);
        var ov = app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides);
        Assert.NotNull(ov);
        Assert.True(ov!.Entities["body"].Add.ContainsKey("game.Armor"));

        app.Step(1.0 / 60.0);
        Assert.True(app.World.Alive(body));

        // Undo pasted components via world.apply -> clears override and restores exact WorldHash!
        await client.ApplyWorldOpsAsync(pasted["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.Null(app.World.Get(body, armor));
        Assert.Null(app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides));
        Assert.Equal(baseHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task SceneInstanceOverridesAndRevertInspectionMethodsHandleFieldComponentEntityAllAndStaleTargets()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        var propToml = """
            id = "e100000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"

            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0

            [[entities]]
            id = "wing"

            [entities.components."game.Health"]
            hp = 40.0
            maxHp = 40.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = propToml,
        });
        var plugin = new PluginDefinition(
            "game.rpc_revert",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", propHandle)));
        app.Step(1.0 / 60.0);
        var baseHash = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();

        var hull = app.World.FindBySceneId("inst/hull")!.Value;

        // Mutate hull.Health (hp & maxHp) and add game.Armor, then remove wing structurally.
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = hull.Raw,
                ["components"] = new JsonObject
                {
                    ["game.Health"] = new JsonObject { ["hp"] = 40.0, ["maxHp"] = 200.0 },
                },
            },
            new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = hull.Raw,
                ["components"] = new JsonObject
                {
                    ["game.Armor"] = new JsonObject { ["value"] = 15 },
                },
            }));

        await client.CallAsync("scene.instance_set_override", new JsonObject
        {
            ["entity"] = inst.Raw,
            ["removeEntity"] = "wing",
        });

        // After structural respawn, re-fetch hull handle.
        hull = app.World.FindBySceneId("inst/hull")!.Value;
        Assert.Null(app.World.FindBySceneId("inst/wing"));

        // scene.instance_overrides accepts BOTH root AND derived member.
        var infoFromRoot = (JsonObject)(await client.CallAsync("scene.instance_overrides", new JsonObject { ["entity"] = inst.Raw }))!;
        var infoFromChild = (JsonObject)(await client.CallAsync("scene.instance_overrides", new JsonObject { ["entity"] = hull.Raw }))!;
        Assert.Equal(inst.Raw, infoFromRoot["instance"]!.GetValue<ulong>());
        Assert.Equal(inst.Raw, infoFromChild["instance"]!.GetValue<ulong>());
        Assert.Equal("inst", infoFromRoot["sceneId"]!.GetValue<string>());
        Assert.Equal("icicle.scene:e100000001", infoFromRoot["scene"]!.GetValue<string>());
        Assert.True(infoFromRoot["hasOverrides"]!.GetValue<bool>());
        Assert.Empty(infoFromRoot["staleTargets"]!.AsArray());

        // 1. Revert single field (hp) in-place -> handle preserved, maxHp=200 & Armor=15 stay!
        var revField = (JsonObject)(await client.CallAsync("scene.instance_revert_override", new JsonObject
        {
            ["entity"] = hull.Raw,
            ["component"] = "game.Health",
            ["field"] = "hp",
        }))!;
        Assert.True(revField["reverted"]!.GetValue<bool>());
        Assert.True(revField["hasOverrides"]!.GetValue<bool>());
        Assert.True(app.World.Alive(hull));
        Assert.Equal(80f, (float)app.World.Get(hull, health)!["hp"]!);
        Assert.Equal(200f, (float)app.World.Get(hull, health)!["maxHp"]!);
        Assert.Equal(15, (int)app.World.Get(hull, armor)!["value"]!);

        // Undo field revert via returned inverse -> hp goes back to 40!
        await client.ApplyWorldOpsAsync(revField["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.Equal(40f, (float)app.World.Get(hull, health)!["hp"]!);

        // 2. Revert single component (game.Armor) in-place -> Armor removed, handle preserved!
        var revComp = (JsonObject)(await client.CallAsync("scene.instance_revert_override", new JsonObject
        {
            ["entity"] = inst.Raw,
            ["target"] = "hull",
            ["component"] = "game.Armor",
        }))!;
        Assert.True(revComp["reverted"]!.GetValue<bool>());
        Assert.True(app.World.Alive(hull));
        Assert.Null(app.World.Get(hull, armor));

        // 3. Revert ALL overrides -> wing restored, hull reset, SceneOverrides removed, exact baseHash!
        var revAll = (JsonObject)(await client.CallAsync("scene.instance_revert_override", new JsonObject
        {
            ["entity"] = inst.Raw,
        }))!;
        Assert.True(revAll["reverted"]!.GetValue<bool>());
        Assert.False(revAll["hasOverrides"]!.GetValue<bool>());
        Assert.NotNull(app.World.FindBySceneId("inst/wing"));
        var hullReset = app.World.FindBySceneId("inst/hull")!.Value;
        Assert.Equal(80f, (float)app.World.Get(hullReset, health)!["hp"]!);
        Assert.Equal(120f, (float)app.World.Get(hullReset, health)!["maxHp"]!);
        Assert.Equal(baseHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());

        // Undo revert-all restores wing removal & hull health override!
        await client.ApplyWorldOpsAsync(revAll["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.Null(app.World.FindBySceneId("inst/wing"));
        var hullRestored = app.World.FindBySceneId("inst/hull")!.Value;
        Assert.Equal(40f, (float)app.World.Get(hullRestored, health)!["hp"]!);

        // 4. Stale target detection: edit source scene to delete "wing" and reload -> staleTargets includes "wing"!
        var propWithoutWing = """
            id = "e100000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"

            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0
            """;
        src.SetText("assets/prop.scene", propWithoutWing);
        app.Assets.Reload("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var staleInfo = (JsonObject)(await client.CallAsync("scene.instance_overrides", new JsonObject { ["entity"] = inst.Raw }))!;
        var staleTargets = staleInfo["staleTargets"]!.AsArray().Select(static n => n!.GetValue<string>()).ToArray();
        Assert.Contains("wing", staleTargets);
    }

    [Fact]
    public async Task SceneInstanceSetOverrideEditsRemovedAndAddedEntitiesWithFailClosedValidationAndUndo()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        var propToml = """
            id = "f100000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"

            [entities.components."game.Health"]
            hp = 80.0

            [[entities]]
            id = "wing"

            [entities.components."game.Health"]
            hp = 40.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = propToml,
        });
        var plugin = new PluginDefinition(
            "game.rpc_set",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", propHandle)));
        app.Step(1.0 / 60.0);
        var baseHash = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();

        // Remove wing via scene.instance_set_override -> immediate despawn, undo restores exact baseHash!
        var remRes = (JsonObject)(await client.CallAsync("scene.instance_set_override", new JsonObject
        {
            ["entity"] = inst.Raw,
            ["removeEntity"] = "wing",
        }))!;
        Assert.Null(app.World.FindBySceneId("inst/wing"));
        Assert.True(remRes["hasOverrides"]!.GetValue<bool>());

        await client.ApplyWorldOpsAsync(remRes["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.NotNull(app.World.FindBySceneId("inst/wing"));
        Assert.Equal(baseHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());

        // Add booster child under hull -> immediate spawn, undo removes it and restores exact baseHash!
        var addRes = (JsonObject)(await client.CallAsync("scene.instance_set_override", new JsonObject
        {
            ["entity"] = inst.Raw,
            ["addEntity"] = new JsonObject
            {
                ["id"] = "booster",
                ["parent"] = "hull",
                ["components"] = new JsonObject
                {
                    ["game.Armor"] = new JsonObject { ["value"] = 99 },
                },
            },
        }))!;
        var booster = app.World.FindBySceneId("inst/booster");
        Assert.True(booster.HasValue);
        Assert.Equal(99, (int)app.World.Get(booster!.Value, armor)!["value"]!);
        Assert.Equal(app.World.FindBySceneId("inst/hull")!.Value, (Entity)app.World.Get(booster.Value, CoreComponents.ChildOf)!["parent"]!);

        await client.ApplyWorldOpsAsync(addRes["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.Null(app.World.FindBySceneId("inst/booster"));
        Assert.Equal(baseHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());

        // Fail-closed: duplicate id, missing parent, transient ~0 path.
        var dupErr = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("scene.instance_set_override", new JsonObject
        {
            ["entity"] = inst.Raw,
            ["addEntity"] = new JsonObject { ["id"] = "hull", ["components"] = new JsonObject() },
        }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, dupErr.Code);

        var missingParentErr = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("scene.instance_set_override", new JsonObject
        {
            ["entity"] = inst.Raw,
            ["addEntity"] = new JsonObject { ["id"] = "bad", ["parent"] = "missing", ["components"] = new JsonObject() },
        }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, missingParentErr.Code);

        var tempErr = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("scene.instance_set_override", new JsonObject
        {
            ["entity"] = inst.Raw,
            ["removeEntity"] = "~0",
        }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, tempErr.Code);
        Assert.Equal(baseHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task SceneInstanceApplyToSourceWritesTomlPreservingAssetIdFoldsIntoVariantAndFailsClosedOnReadOnly()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        var propToml = """
            id = "r100000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"

            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0
            """;

        var variantToml = """
            id = "r100000002"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/prop.scene"

            [overrides.versions]
            "game.Health" = 1

            [overrides.entities.hull.set."game.Health"]
            hp = 150.0
            """;

        var writableSrc = MemoryAssetSource.FromText("game.writable", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = propToml,
            ["assets/variant.scene"] = variantToml,
        });
        var readOnlySrc = MemoryAssetSource.FromText("game.readonly", new Dictionary<string, string>
        {
            ["ro/locked.scene"] = propToml.Replace("r100000001", "r100000003", StringComparison.Ordinal),
        }, prefix: "baked/", isBaked: true);

        var plugin = new PluginDefinition(
            "game.rpc_apply",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, writableSrc, readOnlySrc]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        var varHandle = app.Assets.Load("icicle.scene:assets/variant.scene");
        var roHandle = app.Assets.Load("icicle.scene:baked/ro/locked.scene");
        var anonHandle = app.Assets.Create("icicle.scene:#ephemeral", SceneCodec.ParseRaw(propToml));
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // A. Regular writable .scene with two sibling instances.
        var instA = app.World.Spawn(CoreComponents.SceneId.Init("inst_a"), SceneComponents.SceneInstance.Init(("scene", propHandle)));
        var instB = app.World.Spawn(CoreComponents.SceneId.Init("inst_b"), SceneComponents.SceneInstance.Init(("scene", propHandle)));
        app.Step(1.0 / 60.0);

        var hullA = app.World.FindBySceneId("inst_a/hull")!.Value;
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = hullA.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 35.0 } },
            },
            new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = hullA.Raw,
                ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 22 } },
            }));

        // Apply ONLY game.Health to source -> AssetId preserved, instA retains game.Armor, instB gets hp=35 after Step!
        var applyPartial = (JsonObject)(await client.CallAsync("scene.instance_apply_to_source", new JsonObject
        {
            ["entity"] = instA.Raw,
            ["target"] = "hull",
            ["component"] = "game.Health",
        }))!;
        Assert.True(applyPartial["applied"]!.GetValue<bool>());
        Assert.True(applyPartial["hasOverrides"]!.GetValue<bool>());
        Assert.True(writableSrc.TryGetText("assets/prop.scene", out var writtenPartial));
        Assert.Equal("r100000001", AssetId.AssetIdOf(writtenPartial));
        Assert.Contains("35", writtenPartial, StringComparison.Ordinal);

        app.Step(1.0 / 60.0);
        var hullB = app.World.FindBySceneId("inst_b/hull")!.Value;
        Assert.Equal(35f, (float)app.World.Get(hullB, health)!["hp"]!);
        Assert.Null(app.World.Get(hullB, armor));

        // Apply remaining overrides -> instA hasOverrides=false, instB gets Armor=22 after Step!
        var applyRest = (JsonObject)(await client.CallAsync("scene.instance_apply_to_source", new JsonObject
        {
            ["entity"] = instA.Raw,
        }))!;
        Assert.True(applyRest["applied"]!.GetValue<bool>());
        Assert.False(applyRest["hasOverrides"]!.GetValue<bool>());
        Assert.Null(app.World.GetObject<SceneOverrideSet>(instA, SceneComponents.SceneOverrides));

        app.Step(1.0 / 60.0);
        hullB = app.World.FindBySceneId("inst_b/hull")!.Value;
        Assert.Equal(22, (int)app.World.Get(hullB, armor)!["value"]!);

        // B. Scene Variant writable .scene -> folds into Variant's [overrides] preserving base and AssetId!
        var varInst = app.World.Spawn(CoreComponents.SceneId.Init("var_inst"), SceneComponents.SceneInstance.Init(("scene", varHandle)));
        app.Step(1.0 / 60.0);
        var varHull = app.World.FindBySceneId("var_inst/hull")!.Value;
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = varHull.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["maxHp"] = 300.0 } },
            }));

        var applyVar = (JsonObject)(await client.CallAsync("scene.instance_apply_to_source", new JsonObject
        {
            ["entity"] = varInst.Raw,
        }))!;
        Assert.True(applyVar["applied"]!.GetValue<bool>());
        Assert.False(applyVar["hasOverrides"]!.GetValue<bool>());
        Assert.True(writableSrc.TryGetText("assets/variant.scene", out var writtenVariant));
        Assert.Equal("r100000002", AssetId.AssetIdOf(writtenVariant));
        var parsedVariant = SceneCodec.ParseScene(writtenVariant);
        Assert.Equal("icicle.scene:assets/prop.scene", parsedVariant.Base);
        var varHealthSet = (JsonObject)parsedVariant.Overrides!.Entities["hull"].Set["game.Health"]!;
        Assert.Equal(150.0, varHealthSet["hp"]!.GetValue<double>());
        Assert.Equal(300.0, varHealthSet["maxHp"]!.GetValue<double>());

        // C. Read-only / baked source and anonymous source fail closed with Forbidden!
        var roInst = app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", roHandle)));
        var anonInst = app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", anonHandle)));
        app.Step(1.0 / 60.0);

        var roHull = Assert.Single(app.World.Children(roInst));
        var anonHull = Assert.Single(app.World.Children(anonInst));
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = roHull.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 10.0 } },
            },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = anonHull.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 10.0 } },
            }));

        var roErr = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("scene.instance_apply_to_source", new JsonObject
        {
            ["entity"] = roInst.Raw,
        }));
        Assert.Equal(IcicleErrorCodes.Forbidden, roErr.Code);

        var anonErr = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("scene.instance_apply_to_source", new JsonObject
        {
            ["entity"] = anonInst.Raw,
        }));
        Assert.Equal(IcicleErrorCodes.Forbidden, anonErr.Code);
    }

    [Fact]
    public async Task FailedSceneInstanceReloadAndInvalidOverrideRespawnKeepSubtreeIntact()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();
        const string goodToml = """
            id = "f200000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"

            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0
            """;

        // Valid TOML so AssetStore reloads it, but invalid in PrepareScenePlan (ChildOf self-cycle).
        const string brokenCycleToml = """
            id = "f200000001"
            format = "icicle.scene@1"

            [components]
            "icicle.ChildOf" = 1
            "game.Health" = 1

            [[entities]]
            id = "hull"

            [entities.components."icicle.ChildOf"]
            parent = "hull"

            [entities.components."game.Health"]
            hp = 10.0
            maxHp = 120.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = goodToml,
        });
        var plugin = new PluginDefinition(
            "game.atomic_reload",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", propHandle)));
        // Unrelated entity whose SceneId will collide if an added entity named "clash" is inserted under "inst".
        var unrelated = app.World.Spawn(CoreComponents.SceneId.Init("inst/clash"));
        app.Step(1.0 / 60.0);

        var hullBefore = app.World.FindBySceneId("inst/hull")!.Value;
        Assert.Equal(80f, (float)app.World.Get(hullBefore, health)!["hp"]!);

        // 1. Applying a colliding added entity via scene.instance_set_override fails in PrepareScenePlan:
        //    existing spawned subtree AND SceneOverrides must remain 100% intact!
        var setErr = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("scene.instance_set_override", new JsonObject
        {
            ["entity"] = inst.Raw,
            ["addEntity"] = new JsonObject
            {
                ["id"] = "clash",
                ["components"] = new JsonObject
                {
                    ["game.Health"] = new JsonObject { ["hp"] = 50.0, ["maxHp"] = 100.0 },
                },
            },
        }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, setErr.Code);
        Assert.True(app.World.Alive(hullBefore));
        Assert.True(app.World.Alive(unrelated));
        Assert.Equal(hullBefore, app.World.FindBySceneId("inst/hull"));
        Assert.Equal(80f, (float)app.World.Get(hullBefore, health)!["hp"]!);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides));

        // 2. Hot-reloading prop.scene with a broken PrepareScenePlan scene must keep existing subtree intact!
        src.SetText("assets/prop.scene", brokenCycleToml);
        app.Assets.Reload("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        Assert.True(app.World.Alive(hullBefore));
        Assert.Equal(hullBefore, app.World.FindBySceneId("inst/hull"));
        Assert.Equal(80f, (float)app.World.Get(hullBefore, health)!["hp"]!);
        Assert.Single(app.World.Children(inst));
    }

    [Fact]
    public async Task WorldApplyAndComponentSnippetPasteRollbackAtomicallyWhenOverrideRecordingFails()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();
        var opaqueKind = AssetKindDefinition.DefineSync("game.opaque", static (b, _) => System.Text.Encoding.UTF8.GetString(b), extensions: [".opaque"]);
        var opaqueHolder = ComponentDefinition.Define(
            "game.OpaqueHolder",
            ComponentSchema.Create(("asset", FieldSchema.AssetRef("game.opaque"))));

        const string prefabToml = """
            id = "f300000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1
            "game.Link" = 1

            [[entities]]
            id = "hull"
            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0
            [entities.components."game.Link"]
            target = ""

            [[entities]]
            id = "wing"
            [entities.components."game.Health"]
            hp = 40.0
            maxHp = 100.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prefab.scene"] = prefabToml,
        });
        var plugin = new PluginDefinition(
            "game.atomic_override",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, opaqueKind, opaqueHolder, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var prefabHandle = app.Assets.Load("icicle.scene:assets/prefab.scene");
        var anonOpaque = app.Assets.Create("game.opaque:#secret", "blob");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var outsider = app.World.Spawn(CoreComponents.SceneId.Init("outsider"));
        var normal = app.World.Spawn(
            CoreComponents.SceneId.Init("normal"),
            health.Init(("hp", 50f), ("maxHp", 100f)));
        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", prefabHandle)));
        app.Step(1.0 / 60.0);

        var hull = app.World.FindBySceneId("inst/hull")!.Value;
        var wing = app.World.FindBySceneId("inst/wing")!.Value;
        var hashBefore = WorldHasher.Compute(app.World).Hash;

        // 1. world.apply mutate writing external EntityRef onto derived entity must roll back BOTH entities.
        var mutErr = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = normal.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 99.0 } },
            },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = hull.Raw,
                ["components"] = new JsonObject { ["game.Link"] = new JsonObject { ["target"] = outsider.Raw } },
            })));
        Assert.Equal(IcicleErrorCodes.InvalidParams, mutErr.Code);
        Assert.Equal(50f, (float)app.World.Get(normal, health)!["hp"]!);
        Assert.Equal(Entity.None, (Entity)app.World.Get(hull, link)!["target"]!);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides));
        Assert.Equal(hashBefore, WorldHasher.Compute(app.World).Hash);

        // 2. world.apply insert writing external EntityRef onto derived entity must roll back the inserted component.
        var insErr = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = wing.Raw,
                ["components"] = new JsonObject { ["game.Link"] = new JsonObject { ["target"] = outsider.Raw } },
            })));
        Assert.Equal(IcicleErrorCodes.InvalidParams, insErr.Code);
        Assert.Null(app.World.Get(wing, link));
        Assert.Null(app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides));
        Assert.Equal(hashBefore, WorldHasher.Compute(app.World).Hash);

        // 3. ComponentSnippet.Paste with external EntityRef onto [normal, hull] must fail before mutating ANY target.
        const string badRefSnippet = """
            format = "icicle.components@1"

            [versions]
            "game.Health" = 1
            "game.Link" = 1

            [components."game.Health"]
            hp = 12.0
            maxHp = 100.0

            [components."game.Link"]
            target = "outsider"
            """;
        var pasteRefErr = Assert.Throws<IcicleError>(() => ComponentSnippet.Paste(app.World, [normal, hull], badRefSnippet));
        Assert.Equal(IcicleErrorCodes.InvalidParams, pasteRefErr.Code);
        Assert.Equal(50f, (float)app.World.Get(normal, health)!["hp"]!);
        Assert.Equal(80f, (float)app.World.Get(hull, health)!["hp"]!);
        Assert.Equal(Entity.None, (Entity)app.World.Get(hull, link)!["target"]!);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides));
        Assert.Equal(hashBefore, WorldHasher.Compute(app.World).Hash);

        // 4. ComponentSnippet.Paste with anonymous non-inlineable asset onto [normal, hull] must fail before mutating ANY target.
        Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(anonOpaque)));
        const string badAssetSnippet = """
            format = "icicle.components@1"

            [versions]
            "game.Health" = 1
            "game.OpaqueHolder" = 1

            [components."game.Health"]
            hp = 15.0
            maxHp = 100.0

            [components."game.OpaqueHolder"]
            asset = "game.opaque:#secret"
            """;
        var pasteAssetErr = Assert.Throws<IcicleError>(() => ComponentSnippet.Paste(app.World, [normal, hull], badAssetSnippet));
        Assert.Equal(IcicleErrorCodes.InvalidParams, pasteAssetErr.Code);
        Assert.Equal(50f, (float)app.World.Get(normal, health)!["hp"]!);
        Assert.Null(app.World.Get(normal, opaqueHolder));
        Assert.Equal(80f, (float)app.World.Get(hull, health)!["hp"]!);
        Assert.Null(app.World.Get(hull, opaqueHolder));
        Assert.Null(app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides));
        Assert.Equal(hashBefore, WorldHasher.Compute(app.World).Hash);
    }

    [Fact]
    public async Task ApplyToSourceOnVariantPreservesOwnChildrenNestedOwnInstancesAndPrunesRemovedBaseRefs()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();
        const string turretToml = """
            id = "v400000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "barrel"
            [entities.components."game.Health"]
            hp = 60.0
            maxHp = 100.0
            """;

        const string baseToml = """
            id = "v400000002"
            format = "icicle.scene@1"

            [components]
            "icicle.ChildOf" = 1
            "game.Health" = 1

            [[entities]]
            id = "chassis"
            [entities.components."game.Health"]
            hp = 200.0
            maxHp = 200.0

            [[entities]]
            id = "hull"
            [entities.components."game.Health"]
            hp = 100.0
            maxHp = 100.0

            [[entities]]
            id = "arm"
            [entities.components."icicle.ChildOf"]
            parent = "hull"
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 50.0
            """;

        const string variantToml = """
            id = "v400000003"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/base.scene"

            [components]
            "icicle.ChildOf" = 1
            "icicle.SceneInstance" = 1
            "game.Armor" = 1
            "game.Link" = 1

            [[entities]]
            id = "emblem"
            [entities.components."icicle.ChildOf"]
            parent = "chassis"
            [entities.components."game.Armor"]
            value = 5

            [[entities]]
            id = "hull_tag"
            [entities.components."icicle.ChildOf"]
            parent = "arm"
            [entities.components."game.Armor"]
            value = 7

            [[entities]]
            id = "watcher"
            [entities.components."game.Link"]
            target = "hull"

            [[entities]]
            id = "turret_inst"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/turret.scene"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/turret.scene"] = turretToml,
            ["assets/base.scene"] = baseToml,
            ["assets/variant.scene"] = variantToml,
        });
        var plugin = new PluginDefinition(
            "game.variant_apply_source",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var varHandle = app.Assets.Load("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var varInst = app.World.Spawn(
            CoreComponents.SceneId.Init("v1"),
            SceneComponents.SceneInstance.Init(("scene", varHandle)));
        app.Step(1.0 / 60.0); // spawns variant entities including turret_inst
        app.Step(1.0 / 60.0); // spawns nested turret_inst/barrel

        var barrel = app.World.FindBySceneId("v1/turret_inst/barrel")!.Value;
        Assert.Equal(60f, (float)app.World.Get(barrel, health)!["hp"]!);

        // 1. Mutate child inside Variant's own nested SceneInstance.
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = barrel.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 33.0 } },
            }));

        // 2. Add child "badge" under Variant's own entity "emblem" and grandchild "pin" under "badge",
        //    AND remove inherited base entity "hull" (ancestor of own entity "hull_tag" and target of "watcher").
        _ = await client.CallAsync("scene.instance_set_override", new JsonObject
        {
            ["entity"] = varInst.Raw,
            ["removeEntity"] = "hull",
            ["addedEntities"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "pin",
                    ["parent"] = "badge",
                    ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 11 } },
                },
                new JsonObject
                {
                    ["id"] = "badge",
                    ["parent"] = "emblem",
                    ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 9 } },
                }),
        });

        // 3. Apply all overrides to the Variant source file.
        var applyRes = (JsonObject)(await client.CallAsync("scene.instance_apply_to_source", new JsonObject
        {
            ["entity"] = varInst.Raw,
        }))!;
        Assert.True(applyRes["applied"]!.GetValue<bool>());
        Assert.False(applyRes["hasOverrides"]!.GetValue<bool>());

        // Spawn a fresh instance from the saved & reloaded Variant file and verify all 3 behaviors!
        var varInst2 = app.World.Spawn(
            CoreComponents.SceneId.Init("v2"),
            SceneComponents.SceneInstance.Init(("scene", varHandle)));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);

        Assert.Equal("ready", SceneCodec.GetSceneInstanceState(app.World, varInst2)!.State);
        var badge2 = app.World.FindBySceneId("v2/badge");
        var pin2 = app.World.FindBySceneId("v2/pin");
        var emblem2 = app.World.FindBySceneId("v2/emblem");
        Assert.True(badge2.HasValue);
        Assert.True(pin2.HasValue);
        Assert.True(emblem2.HasValue);
        Assert.Equal(emblem2.Value, ValueCodec.TryGetParent(app.World, badge2.Value));
        Assert.Equal(badge2.Value, ValueCodec.TryGetParent(app.World, pin2.Value));
        Assert.Equal(9, (int)app.World.Get(badge2.Value, armor)!["value"]!);
        Assert.Equal(11, (int)app.World.Get(pin2.Value, armor)!["value"]!);

        var barrel2 = app.World.FindBySceneId("v2/turret_inst/barrel");
        Assert.True(barrel2.HasValue);
        Assert.Equal(33f, (float)app.World.Get(barrel2.Value, health)!["hp"]!);

        Assert.Null(app.World.FindBySceneId("v2/hull"));
        Assert.Null(app.World.FindBySceneId("v2/arm"));
        Assert.Null(app.World.FindBySceneId("v2/hull_tag"));
        var watcher2 = app.World.FindBySceneId("v2/watcher");
        Assert.True(watcher2.HasValue);
        Assert.Equal(Entity.None, (Entity)app.World.Get(watcher2.Value, link)!["target"]!);
    }

    [Fact]
    public async Task AncestorVariantChainCyclesFailClosedImmediatelyWithoutDuplicateLayerOrDeepExpansion()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        const string sceneA = """
            id = "c500000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "node"
            [entities.components."game.Health"]
            hp = 10.0
            maxHp = 10.0
            """;

        const string sceneB = """
            id = "c500000002"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/a.scene"

            [overrides.versions]
            "game.Health" = 1

            [overrides.entities.node.set."game.Health"]
            hp = 20.0
            """;

        const string baseScene = """
            id = "c500000003"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "marker"
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 50.0
            """;

        const string variantWithBaseInstance = """
            id = "c500000004"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/base.scene"

            [components]
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "inner_base"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/base.scene"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/a.scene"] = sceneA,
            ["assets/b.scene"] = sceneB,
            ["assets/base.scene"] = baseScene,
            ["assets/var.scene"] = variantWithBaseInstance,
        });
        var plugin = new PluginDefinition(
            "game.variant_cycles",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var aHandle = app.Assets.Load("icicle.scene:assets/a.scene");
        var bHandle = app.Assets.Load("icicle.scene:assets/b.scene");
        var varHandle = app.Assets.Load("icicle.scene:assets/var.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // Case A: SceneInstance(A) with override inserting SceneInstance(B) where B has base = A.
        // TryRespawnSceneInstance must detect the Variant-chain ancestor cycle immediately with 0 children.
        var instA = app.World.Spawn(
            CoreComponents.SceneId.Init("inst_a"),
            SceneComponents.SceneInstance.Init(("scene", aHandle)));
        app.Step(1.0 / 60.0);
        Assert.Equal("ready", SceneCodec.GetSceneInstanceState(app.World, instA)!.State);

        _ = await client.CallAsync("scene.instance_set_override", new JsonObject
        {
            ["entity"] = instA.Raw,
            ["addEntity"] = new JsonObject
            {
                ["id"] = "nest_b",
                ["components"] = new JsonObject
                {
                    ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/b.scene" },
                },
            },
        });
        var nestB = app.World.FindBySceneId("inst_a/nest_b")!.Value;
        Assert.Empty(app.World.Children(nestB));
        Assert.Equal("unavailable", SceneCodec.GetSceneInstanceState(app.World, nestB)!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(bHandle)));

        app.Step(1.0 / 60.0);
        Assert.Empty(app.World.Children(nestB));

        // Case B: SceneInstance(Var) where Var has base = Base and contains SceneInstance(Base).
        // Must detect ancestor Variant-chain cycle immediately without spawning an extra duplicate layer.
        var instV = app.World.Spawn(
            CoreComponents.SceneId.Init("inst_v"),
            SceneComponents.SceneInstance.Init(("scene", varHandle)));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);

        var innerBase = app.World.FindBySceneId("inst_v/inner_base")!.Value;
        Assert.Empty(app.World.Children(innerBase));
        Assert.Equal("unavailable", SceneCodec.GetSceneInstanceState(app.World, innerBase)!.State);
    }

    [Fact]
    public async Task MergeDeduplicatesAddedEntitiesDropsCancelledTombstonesAndAppliesIndexedArrayPatches()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        const string baseToml = """
            id = "m800000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"
            [entities.components."game.Health"]
            hp = 100.0
            maxHp = 100.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/base.scene"] = baseToml,
        });
        var plugin = new PluginDefinition(
            "game.merge_edge",
            requires: [TransformPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();

        // 1. Outer addedEntity with same Id replaces inner addedEntity (no duplicate Id);
        //    outer removing an inner-only addedEntity drops it from both addedEntities AND removedEntities;
        //    outer indexed array patch merged into inner `add` and inner `addedEntities` expands defaults cleanly.
        var inner = new SceneOverrideSet(
            versions: new Dictionary<string, int>
            {
                ["game.Health"] = 1,
                ["icicle.Transform"] = 1,
            },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["hull"] = new SceneEntityOverride(
                    add: new Dictionary<string, JsonNode?>
                    {
                        ["icicle.Transform"] = new JsonObject
                        {
                            ["scale"] = new JsonArray(2.0, 2.0, 2.0),
                        },
                    }),
            },
            removedEntities: [],
            addedEntities:
            [
                new SceneAddedEntity("dup_ent", null, new JsonObject
                {
                    ["game.Health"] = new JsonObject { ["hp"] = 10.0, ["maxHp"] = 10.0 },
                }),
                new SceneAddedEntity("temp_ent", null, new JsonObject
                {
                    ["game.Health"] = new JsonObject { ["hp"] = 20.0, ["maxHp"] = 20.0 },
                }),
                new SceneAddedEntity("moved_ent", null, new JsonObject
                {
                    ["icicle.Transform"] = new JsonObject { ["scale"] = new JsonArray(3.0, 3.0, 3.0) },
                }),
            ]);

        var outer = new SceneOverrideSet(
            versions: new Dictionary<string, int>
            {
                ["game.Health"] = 1,
                ["icicle.Transform"] = 1,
            },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["hull"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["icicle.Transform"] = new JsonObject
                        {
                            ["translation"] = new JsonObject { ["1"] = 5.0 },
                        },
                    }),
                ["moved_ent"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["icicle.Transform"] = new JsonObject
                        {
                            ["translation"] = new JsonObject { ["2"] = 9.0 },
                        },
                    }),
            },
            removedEntities: ["temp_ent"],
            addedEntities:
            [
                new SceneAddedEntity("dup_ent", null, new JsonObject
                {
                    ["game.Health"] = new JsonObject { ["hp"] = 99.0, ["maxHp"] = 100.0 },
                }),
            ]);

        var merged = SceneOverrides.Merge(app.Registry, inner, outer);

        // Deduplicated by Id (outer wins) and temp_ent cancelled out cleanly (not in removedEntities).
        Assert.DoesNotContain("temp_ent", merged.RemovedEntities);
        Assert.Equal(2, merged.AddedEntities.Count);
        var dup = Assert.Single(merged.AddedEntities, static a => a.Id == "dup_ent");
        Assert.Equal(99.0, dup.Components["game.Health"]!["hp"]!.GetValue<double>());

        // Applying merged overrides and spawning must cleanly materialize indexed array patches against schema defaults!
        var baseDoc = SceneCodec.ParseRaw(baseToml);
        var effective = SceneOverrides.ApplyToDocument(app.World, baseDoc, merged);
        _ = SceneCodec.LoadScene(app.World, effective, SceneLoadMode.Replace);

        var hull = app.World.FindBySceneId("hull")!.Value;
        var hullTf = app.World.Get(hull, CoreComponents.Transform)!;
        Assert.Equal([0f, 5f, 0f], (float[])hullTf["translation"]!);
        Assert.Equal([2f, 2f, 2f], (float[])hullTf["scale"]!);

        var moved = app.World.FindBySceneId("moved_ent")!.Value;
        var movedTf = app.World.Get(moved, CoreComponents.Transform)!;
        Assert.Equal([0f, 0f, 9f], (float[])movedTf["translation"]!);
        Assert.Equal([3f, 3f, 3f], (float[])movedTf["scale"]!);

        var spawnedDup = app.World.FindBySceneId("dup_ent")!.Value;
        Assert.Equal(99f, (float)app.World.Get(spawnedDup, health)!["hp"]!);
        Assert.Null(app.World.FindBySceneId("temp_ent"));
    }

    [Fact]
    public async Task LongestPrefixNestedInstanceAndFoldedAddedEntityParentWorkCorrectly()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();

        const string zoneOuterToml = """
            id = "p800000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "floor"
            [entities.components."game.Health"]
            hp = 10.0
            maxHp = 10.0
            """;

        const string shopToml = """
            id = "p800000002"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "counter"
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0
            """;

        const string compoundToml = """
            id = "p800000003"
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

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/zone_outer.scene"] = zoneOuterToml,
            ["assets/shop.scene"] = shopToml,
            ["assets/compound.scene"] = compoundToml,
        });
        var plugin = new PluginDefinition(
            "game.longest_prefix",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var compHandle = app.Assets.Load("icicle.scene:assets/compound.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // Overrides target "zone/shop/counter" (longest prefix is "zone/shop", NOT "zone")
        // AND add a 2-level addedEntity chain ("sight" listed BEFORE "mount") folded into "zone/shop"!
        var rootOv = new SceneOverrideSet(
            versions: new Dictionary<string, int>
            {
                ["game.Health"] = 1,
                ["game.Armor"] = 1,
            },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["zone/shop/counter"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["game.Health"] = new JsonObject { ["hp"] = 75.0 },
                    }),
            },
            removedEntities: [],
            addedEntities:
            [
                new SceneAddedEntity("sight", "mount", new JsonObject
                {
                    ["game.Armor"] = new JsonObject { ["value"] = 8 },
                }),
                new SceneAddedEntity("mount", "zone/shop/counter", new JsonObject
                {
                    ["game.Armor"] = new JsonObject { ["value"] = 4 },
                }),
            ]);

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("root"),
            SceneComponents.SceneInstance.Init(("scene", compHandle)),
            SceneComponents.SceneOverrides.Init(rootOv));
        app.Step(1.0 / 60.0); // spawns zone & zone/shop
        app.Step(1.0 / 60.0); // spawns nested shop children (counter, mount, sight)

        var counter = app.World.FindBySceneId("root/zone/shop/counter");
        var mount = app.World.FindBySceneId("root/zone/shop/mount");
        var sight = app.World.FindBySceneId("root/zone/shop/sight");
        Assert.True(counter.HasValue);
        Assert.True(mount.HasValue);
        Assert.True(sight.HasValue);
        Assert.Equal(75f, (float)app.World.Get(counter.Value, health)!["hp"]!);
        Assert.Equal(counter.Value, ValueCodec.TryGetParent(app.World, mount.Value));
        Assert.Equal(mount.Value, ValueCodec.TryGetParent(app.World, sight.Value));
        Assert.Equal(4, (int)app.World.Get(mount.Value, armor)!["value"]!);
        Assert.Equal(8, (int)app.World.Get(sight.Value, armor)!["value"]!);

        // Editing counter back to its base hp=50 via world.apply must resolve base via longest prefix "zone/shop"
        // and remove the now-redundant set override cleanly!
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = counter.Value.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 50.0 } },
            }));
        var afterOv = app.World.GetObject<SceneOverrideSet>(root, SceneComponents.SceneOverrides)!;
        Assert.False(afterOv.Entities.ContainsKey("zone/shop/counter"));
    }
}
