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
        Assert.Equal(
            """[{"op":"insert","entity":"inst/hull","components":{"game.Health":{"hp":40,"maxHp":200}},"restore":true,"expect":{"game.Health":{"hp":80,"maxHp":200}}}]""",
            JsonUtil.ToCompactJson(revField["inverse"]));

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
        var priorAll = app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides)!;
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

        Assert.Equal(
            """[{"op":"insert","entity":"inst","components":{"icicle.SceneOverrides":""" + JsonUtil.ToCompactJson(priorAll.ToJson()) + """},"restore":true,"expect":{"icicle.SceneOverrides":null}}]""",
            JsonUtil.ToCompactJson(revAll["inverse"]));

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
    public async Task SetOverrideOnAnInstanceInsideItsOwnSceneStillRejectsOverridesTheSceneCannotTake()
    {
        var (reqBase, health, _, _, _, _, _, _) = MakeTestComponents();

        const string propToml = """
            id = "f100000009"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"

            [entities.components."game.Health"]
            hp = 80.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = propToml,
        });
        var plugin = new PluginDefinition(
            "game.rpc_set_cycle",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();

        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var outer = app.World.Spawn(
            CoreComponents.SceneId.Init("outer"),
            SceneComponents.SceneInstance.Init(("scene", propHandle)));
        app.Step(1.0 / 60.0);
        var nested = app.World.Spawn(
            CoreComponents.SceneId.Init("nested"),
            SceneComponents.SceneInstance.Init(("scene", propHandle)),
            CoreComponents.ChildOf.Init(("parent", outer)));
        app.Step(1.0 / 60.0);
        Assert.Empty(app.World.Children(nested));

        void AddDuplicateHull(Entity instance) =>
            SceneOverrides.SetStructural(app.World, instance, new SceneOverrides.StructuralEdit(AddEntity: new SceneAddedEntity("hull")));

        // The nested instance never spawns, but overrides its Scene cannot take are refused the same way.
        var expected = Assert.Throws<IcicleError>(() => AddDuplicateHull(outer));
        var refused = Assert.Throws<IcicleError>(() => AddDuplicateHull(nested));
        Assert.Equal(IcicleErrorCodes.InvalidParams, refused.Code);
        Assert.Equal(expected.Message, refused.Message);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(nested, SceneComponents.SceneOverrides));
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

        // 1. Adding a colliding added entity fails in PrepareScenePlan:
        //    existing spawned subtree AND SceneOverrides must remain 100% intact!
        var setErr = Assert.Throws<IcicleError>(() => SceneOverrides.SetStructural(app.World, inst, new SceneOverrides.StructuralEdit(
            AddEntity: new SceneAddedEntity("clash", components: new JsonObject
            {
                ["game.Health"] = new JsonObject { ["hp"] = 50.0, ["maxHp"] = 100.0 },
            }))));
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

    private sealed record InstanceFixture(App App, Entity Normal, Entity Instance, Entity Hull, Entity Wing) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    // "normal" sits outside any Scene Instance; "inst" instantiates a prefab whose members are "inst/hull" and "inst/wing".
    private static async Task<InstanceFixture> StartInstanceFixtureAsync(params IRegistrable[] register)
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
            requires: [InspectionPlugin.Instance, WorldStreamingPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, opaqueKind, opaqueHolder, src, .. register]);

        var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var prefabHandle = app.Assets.Load("icicle.scene:assets/prefab.scene");
        app.Assets.Create("game.opaque:#secret", "blob");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        app.World.Spawn(CoreComponents.SceneId.Init("outsider"));
        var normal = app.World.Spawn(
            CoreComponents.SceneId.Init("normal"),
            health.Init(("hp", 50f), ("maxHp", 100f)));
        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", prefabHandle)));
        app.Step(1.0 / 60.0);
        return new InstanceFixture(app, normal, inst, app.World.FindBySceneId("inst/hull")!.Value, app.World.FindBySceneId("inst/wing")!.Value);
    }

    // Writes the same whole Component value through world.apply inserts or one pasted Component Snippet.
    private static async Task<IcicleError> RejectWriteAsync(App app, bool paste, Entity[] targets, string component, string field, string value)
    {
        if (paste)
        {
            var snippet = $"""
                format = "icicle.components@1"
                [versions]
                "{component}" = 1
                [components."{component}"]
                {field} = "{value}"
                """;
            return Assert.Throws<IcicleError>(() => ComponentSnippet.Paste(app.World, targets, snippet));
        }
        var ops = new JsonArray();
        foreach (var target in targets)
        {
            ops.Add((JsonNode?)new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = target.Raw,
                ["components"] = new JsonObject { [component] = new JsonObject { [field] = value } },
            });
        }
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        return await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(ops));
    }

    [Theory]
    [InlineData(false, "game.Link", "target", "outsider")]
    [InlineData(true, "game.Link", "target", "outsider")]
    [InlineData(false, "game.OpaqueHolder", "asset", "game.opaque:#secret")]
    [InlineData(true, "game.OpaqueHolder", "asset", "game.opaque:#secret")]
    public async Task OverrideRecordingFailureOnALaterTargetRollsBackEveryTarget(bool paste, string component, string field, string value)
    {
        await using var f = await StartInstanceFixtureAsync();
        var world = f.App.World;
        var hashBefore = WorldHasher.Compute(world).Hash;

        // The normal Entity is written first; the Scene Instance member then cannot record the value as a Scene Override.
        var error = await RejectWriteAsync(f.App, paste, [f.Normal, f.Hull], component, field, value);

        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.DoesNotContain(world.LocateOrThrow(f.Normal).Archetype.Components, c => c.Id == component);
        Assert.Null(world.GetObject<SceneOverrideSet>(f.Instance, SceneComponents.SceneOverrides));
        Assert.Equal(hashBefore, WorldHasher.Compute(world).Hash);
    }

    [Fact]
    public async Task FailedMutateOfAMemberRollsBackTheEarlierMutate()
    {
        await using var f = await StartInstanceFixtureAsync();
        var world = f.App.World;
        var client = new ProtocolClient(f.App.Inspection!.CreateHandler());
        var hashBefore = WorldHasher.Compute(world).Hash;

        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = f.Normal.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 99.0 } },
            },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = f.Hull.Raw,
                ["components"] = new JsonObject { ["game.Link"] = new JsonObject { ["target"] = "outsider" } },
            })));

        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Null(world.GetObject<SceneOverrideSet>(f.Instance, SceneComponents.SceneOverrides));
        Assert.Equal(hashBefore, WorldHasher.Compute(world).Hash);
    }

    [Fact]
    public async Task PastingAnInstanceRootCopyAppliesItsOverridesAndUndoRestoresTheWorld()
    {
        await using var f = await StartInstanceFixtureAsync();
        var world = f.App.World;
        var client = new ProtocolClient(f.App.Inspection!.CreateHandler());
        var health = SceneOverrides.BuildComponentMap(world.Registry)["game.Health"];
        await client.ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = "mutate",
            ["entity"] = f.Hull.Raw,
            ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 7.0 } },
        }));
        var other = world.Spawn(
            CoreComponents.SceneId.Init("other"),
            SceneComponents.SceneInstance.Init(("scene", world.Get(f.Instance, SceneComponents.SceneInstance)!["scene"])));
        var plain = world.Spawn(CoreComponents.SceneId.Init("plain"));
        f.App.Step(1.0 / 60.0);
        var hashBefore = WorldHasher.Compute(world).Hash;

        var copied = ComponentSnippet.Copy(world, f.Instance).Text;

        // A spawned instance respawns at once with the pasted overrides.
        var pasted = ComponentSnippet.Paste(world, [other], copied);
        Assert.Equal(7f, (float)world.Get(world.FindBySceneId("other/hull")!.Value, health)!["hp"]!);
        await client.ApplyWorldOpsAsync(pasted.Inverse);
        Assert.Equal(hashBefore, WorldHasher.Compute(world).Hash);

        // A plain Entity becomes an instance and spawns its subtree with the overrides on the next Step.
        ComponentSnippet.Paste(world, [plain], copied);
        f.App.Step(1.0 / 60.0);
        Assert.Equal(7f, (float)world.Get(world.FindBySceneId("plain/hull")!.Value, health)!["hp"]!);
    }

    private static JsonArray InsertPrefabInstance(Entity entity) => new(new JsonObject
    {
        ["op"] = "insert",
        ["entity"] = entity.Raw,
        ["components"] = new JsonObject
        {
            ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/prefab.scene" },
        },
    });

    [Fact]
    public async Task UndoingSceneInstanceInsertOnAPlainEntityRemovesItsSpawnedSubtree()
    {
        await using var f = await StartInstanceFixtureAsync();
        var world = f.App.World;
        var client = new ProtocolClient(f.App.Inspection!.CreateHandler());
        var plain = world.Spawn(CoreComponents.SceneId.Init("plain"));
        f.App.Step(1.0 / 60.0);
        var before = WorldHasher.Compute(world).Hash;

        var inserted = await client.ApplyWorldOpsAsync(InsertPrefabInstance(plain));
        f.App.Step(1.0 / 60.0);
        Assert.NotNull(world.FindBySceneId("plain/hull"));
        var spawned = WorldHasher.Compute(world).Hash;

        var undone = await client.ApplyWorldOpsAsync(inserted!["inverse"]!.AsArray());
        Assert.Empty(world.Children(plain));
        Assert.Null(world.Get(plain, SceneComponents.SpawnedScene));
        f.App.Step(1.0 / 60.0);
        Assert.Empty(world.Children(plain));
        Assert.Equal(before, WorldHasher.Compute(world).Hash);

        await client.ApplyWorldOpsAsync(undone!["inverse"]!.AsArray());
        f.App.Step(1.0 / 60.0);
        Assert.NotNull(world.FindBySceneId("plain/hull"));
        Assert.Equal(spawned, WorldHasher.Compute(world).Hash);
    }

    [Theory]
    [InlineData("icicle.SceneInstance", false)]
    [InlineData("icicle.SceneInstance", true)]
    [InlineData("icicle.SubScene", false)]
    public async Task AnEntityWithChildrenCannotBecomeASceneInstance(string component, bool paste)
    {
        await using var f = await StartInstanceFixtureAsync();
        var world = f.App.World;
        var kid = world.Spawn(CoreComponents.SceneId.Init("kid"), CoreComponents.ChildOf.Init(("parent", f.Normal)));
        var before = WorldHasher.Compute(world).Hash;

        var error = await RejectWriteAsync(f.App, paste, [f.Normal], component, "scene", "icicle.scene:assets/prefab.scene");

        Assert.Equal(IcicleErrorCodes.Forbidden, error.Code);
        Assert.Equal(f.Normal.Raw, error.Data!["entity"]!.GetValue<ulong>());
        Assert.Contains(component, error.Message);
        f.App.Step(1.0 / 60.0);
        Assert.Equal([kid], world.Children(f.Normal));
        Assert.Equal(before, WorldHasher.Compute(world).Hash);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingASceneInstanceThatHasNotSpawnedKeepsTheEntitysOwnChildren(bool batchFails)
    {
        await using var f = await StartInstanceFixtureAsync();
        var world = f.App.World;
        var kid = world.Spawn(CoreComponents.SceneId.Init("kid"), CoreComponents.ChildOf.Init(("parent", f.Normal)));
        world.Insert(f.Normal, SceneComponents.SceneInstance.Init(("scene", world.Get(f.Instance, SceneComponents.SceneInstance)!["scene"])));
        var ops = new JsonArray(new JsonObject
        {
            ["op"] = "remove",
            ["entity"] = f.Normal.Raw,
            ["components"] = new JsonArray("icicle.SceneInstance"),
        });
        if (batchFails) ops.Add((JsonNode?)new JsonObject { ["op"] = "set_resource", ["resource"] = "game.Missing", ["value"] = new JsonObject() });

        var apply = new ProtocolClient(f.App.Inspection!.CreateHandler()).ApplyWorldOpsAsync(ops);

        if (batchFails) Assert.Equal(IcicleErrorCodes.UnknownName, (await Assert.ThrowsAsync<IcicleError>(() => apply)).Code);
        else await apply;
        Assert.Equal([kid], world.Children(f.Normal));
        Assert.Equal(batchFails, ValueCodec.IsSceneInstance(world, f.Normal));
    }

    // "inst", or its member "inst/hull" made a Scene Instance through an override of "inst"; and an Entity it spawned.
    private static async Task<(Entity Instance, string Spawned)> SpawnedInstanceAsync(InstanceFixture f, ProtocolClient client, bool member)
    {
        if (!member) return (f.Instance, "inst/hull");
        f.App.Assets.Create("icicle.scene:assets/part.scene", JsonNode.Parse("""
            { "format": "icicle.scene@1", "entities": [{ "id": "part", "components": {} }] }
            """)!.AsObject());
        f.App.Step(1.0 / 60.0);
        await client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"insert","entity":"inst/hull","components":{"icicle.SceneInstance":{"scene":"icicle.scene:assets/part.scene"}}}]
            """)!.AsArray());
        f.App.Step(1.0 / 60.0);
        return (f.Hull, "inst/hull/part");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingSceneInstanceRemovesItsSpawnedSubtreeAndUndoSpawnsItAgain(bool member)
    {
        await using var f = await StartInstanceFixtureAsync();
        var world = f.App.World;
        var client = new ProtocolClient(f.App.Inspection!.CreateHandler());
        var (instance, spawned) = await SpawnedInstanceAsync(f, client, member);
        Assert.NotNull(world.FindBySceneId(spawned));
        var before = WorldHasher.Compute(world).Hash;

        var removed = await client.ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = "remove",
            ["entity"] = instance.Raw,
            ["components"] = new JsonArray("icicle.SceneInstance"),
        }));
        Assert.Empty(world.Children(instance));
        Assert.Null(world.Get(instance, SceneComponents.SpawnedScene));

        await client.ApplyWorldOpsAsync(removed!["inverse"]!.AsArray());
        f.App.Step(1.0 / 60.0);
        Assert.NotNull(world.FindBySceneId(spawned));
        Assert.Equal(before, WorldHasher.Compute(world).Hash);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedBatchThatRemovedSceneInstancePutsItsSpawnedSubtreeBack(bool member)
    {
        await using var f = await StartInstanceFixtureAsync();
        var world = f.App.World;
        var client = new ProtocolClient(f.App.Inspection!.CreateHandler());
        await MutateHpAsync(client, f.Wing, 7.0);
        var (instance, spawned) = await SpawnedInstanceAsync(f, client, member);
        var before = WorldHasher.Compute(world).Hash;

        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "remove",
                ["entity"] = instance.Raw,
                ["components"] = new JsonArray("icicle.SceneInstance", "icicle.SceneOverrides"),
            },
            new JsonObject { ["op"] = "set_resource", ["resource"] = "game.Missing", ["value"] = new JsonObject() })));

        Assert.Equal(IcicleErrorCodes.UnknownName, error.Code);
        Assert.NotNull(world.FindBySceneId(spawned));
        var health = SceneOverrides.BuildComponentMap(world.Registry)["game.Health"];
        Assert.Equal(7f, (float)world.Get(world.FindBySceneId("inst/wing")!.Value, health)!["hp"]!);
        Assert.Equal(before, WorldHasher.Compute(world).Hash);
    }

    [Fact]
    public async Task AFailedBatchThatCannotBeUndoneNamesTheSceneInstanceItLeavesUnspawned()
    {
        var fragile = ResourceDefinition.DefineObject<string>(
            "game.Fragile",
            serializer: new ValueSerializer<string>(
                static s => JsonValue.Create(s),
                static j => j!.GetValue<string>() is "unloadable" ? throw new InvalidOperationException("cannot load it") : j.GetValue<string>()));
        await using var f = await StartInstanceFixtureAsync(fragile);
        var world = f.App.World;
        world.InsertObjectResource(fragile, "unloadable");
        var overrides = new SceneOverrideSet(removedEntities: ["wing"]);
        world.Insert(f.Instance, SceneComponents.SceneOverrides.Init(overrides));
        f.App.Step(1.0 / 60.0);
        Assert.True(f.App.Assets.Release("icicle.scene:assets/prefab.scene"));
        f.App.Assets.ApplyPending();

        var error = await Assert.ThrowsAsync<IcicleError>(() => new ProtocolClient(f.App.Inspection!.CreateHandler()).ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"set_resource","resource":"game.Fragile","value":"loaded"},
             {"op":"remove","entity":"inst","components":["icicle.SceneInstance"]},
             {"op":"set_resource","resource":"game.Missing","value":{}}]
            """)!.AsArray()));

        Assert.Equal(IcicleErrorCodes.BadState, error.Code);
        Assert.Contains("game.Missing", error.Message);
        Assert.Contains("cannot load it", error.Message);
        Assert.Contains($"Scene Instance {f.Instance} is left unspawned", error.Message);
        Assert.Equal(f.Instance.Raw, error.Data!["entity"]!.GetValue<ulong>());
        Assert.Empty(world.Children(f.Instance));
        Assert.Equal(overrides.ContentHash, world.GetObject<SceneOverrideSet>(f.Instance, SceneComponents.SceneOverrides)!.ContentHash);
    }

    [Theory]
    [InlineData("member parent", false)]
    [InlineData("member parent", true)]
    [InlineData("parent inside instance", false)]
    [InlineData("parent inside instance", true)]
    [InlineData("cycle", false)]
    [InlineData("cycle", true)]
    [InlineData("member without stable path", false)]
    [InlineData("member without stable path", true)]
    public async Task ApplyAndPasteRejectUnwritableTargetsAlike(string rule, bool paste)
    {
        await using var f = await StartInstanceFixtureAsync();
        var world = f.App.World;
        world.Spawn(CoreComponents.SceneId.Init("kid"), CoreComponents.ChildOf.Init(("parent", f.Normal)));
        var stray = world.Spawn(CoreComponents.ChildOf.Init(("parent", f.Hull)));
        var hashBefore = WorldHasher.Compute(world).Hash;

        var (target, component, field, value, code, message) = rule switch
        {
            "member parent" => (f.Hull, "icicle.ChildOf", "parent", "normal", IcicleErrorCodes.Forbidden,
                "Cannot modify \"icicle.ChildOf\" on an Entity inside a Scene Instance subtree."),
            "parent inside instance" => (f.Normal, "icicle.ChildOf", "parent", "inst", IcicleErrorCodes.Forbidden,
                $"Cannot parent Entity {f.Normal} inside a Scene Instance subtree."),
            "cycle" => (f.Normal, "icicle.ChildOf", "parent", "kid", IcicleErrorCodes.InvalidParams,
                "reparenting forms a hierarchy cycle"),
            _ => (stray, "game.Link", "target", "", IcicleErrorCodes.InvalidParams,
                $"Entity {stray} inside a Scene Instance has no stable Scene Id path and cannot record overrides"),
        };
        var error = await RejectWriteAsync(f.App, paste, [target], component, field, value);

        Assert.Equal(code, error.Code);
        Assert.Contains(message, error.Message);
        Assert.Equal(hashBefore, WorldHasher.Compute(world).Hash);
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
        _ = SceneOverrides.SetStructural(app.World, varInst, new SceneOverrides.StructuralEdit(
            RemoveEntity: "hull",
            AddedEntities:
            [
                new SceneAddedEntity("pin", "badge", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 11 } }),
                new SceneAddedEntity("badge", "emblem", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 9 } }),
            ]));

        // 3. Apply all overrides to the Variant source file.
        var applyRes = await SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), varInst, null, null);
        Assert.True(applyRes.Applied);
        Assert.False(applyRes.HasOverrides);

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
    public async Task ApplyToSourceRemovingABaseEntityFailsClosedWhenTheSourceVariantBaseCannotBeResolved()
    {
        var (reqBase, health, armor, tag, render, link, _, _) = MakeTestComponents();
        const string baseToml = """
            id = "v410000001"
            format = "icicle.scene@1"

            [components]
            "icicle.ChildOf" = 1
            "game.Health" = 1

            [[entities]]
            id = "hull"
            [entities.components."game.Health"]
            hp = 100.0
            maxHp = 100.0

            [[entities]]
            id = "arm"
            [entities.components."icicle.ChildOf"]
            parent = "hull"
            """;
        const string variantToml = """
            id = "v410000002"
            format = "icicle.scene@1"
            base = "icicle.scene:assets/base.scene"
            """;
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/base.scene"] = baseToml,
            ["assets/variant.scene"] = variantToml,
        });
        var plugin = new PluginDefinition(
            "game.variant_apply_broken_base",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, tag, render, link, src]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var varHandle = app.Assets.Load("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        var varInst = app.World.Spawn(CoreComponents.SceneId.Init("v1"), SceneComponents.SceneInstance.Init(("scene", varHandle)));
        app.Step(1.0 / 60.0);
        _ = SceneOverrides.SetStructural(app.World, varInst, new SceneOverrides.StructuralEdit(RemoveEntity: "hull"));

        // The file on disk now names a base that is not an Asset Reference; the loaded Scene still has the old one.
        var brokenToml = variantToml.Replace("icicle.scene:assets/base.scene", "no-kind-here", StringComparison.Ordinal);
        src.SetText("assets/variant.scene", brokenToml);

        var err = await Assert.ThrowsAsync<IcicleError>(() => SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), varInst, null, null));
        Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);
        Assert.True(src.TryGetText("assets/variant.scene", out var onDisk));
        Assert.Equal(brokenToml, onDisk);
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

        _ = SceneOverrides.SetStructural(app.World, instA, new SceneOverrides.StructuralEdit(
            AddEntity: new SceneAddedEntity("nest_b", components: new JsonObject
            {
                ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/b.scene" },
            })));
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

        var innerPaths = new ScenePathMap(
        [
            new ScenePath("dup_ent", ScenePathSource.AddedEntity, [], AddedIndex: 0),
            new ScenePath("temp_ent", ScenePathSource.AddedEntity, [], AddedIndex: 1),
            new ScenePath("moved_ent", ScenePathSource.AddedEntity, [], AddedIndex: 2),
        ]);
        var merged = SceneOverrides.Merge(app.Registry, inner, outer, innerPaths);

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

    [Fact]
    public async Task InsertingOrPastingComponentWithOmittedEntityRefDefaultsToEntityNone()
    {
        var rigLink = ComponentDefinition.Define(
            "game.RigLink",
            ComponentSchema.Create(
                ("target", FieldSchema.EntityRef),
                ("weight", FieldSchema.F32.Default(1f))));

        const string baseToml = """
            id = "e200000001"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1

            [[entities]]
            id = "hero"

            [entities.components."icicle.Transform"]
            translation = [0.0, 0.0, 0.0]
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/base.scene"] = baseToml,
        });
        var plugin = new PluginDefinition(
            "game.entityrefdef",
            requires: [TransformPlugin.Instance, InspectionPlugin.Instance],
            register: [rigLink, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        // Spawn an outside entity first so index 0 gen 0 is alive outside the SceneInstance!
        var outsideZero = app.World.Spawn(CoreComponents.SceneId.Init("outside_zero"));
        Assert.Equal(0u, outsideZero.Index);
        Assert.Equal(0u, outsideZero.Generation);

        var normalEnt = app.World.Spawn(CoreComponents.SceneId.Init("normal_ent"));
        var sceneHandle = app.Assets.Load("icicle.scene:assets/base.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", sceneHandle)));
        app.Step(1.0 / 60.0);
        var derivedHero = app.World.FindBySceneId("inst/hero")!.Value;

        // 1. world.apply insert with omitted EntityRef field on both normal and derived entities.
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = normalEnt.Raw,
                ["components"] = new JsonObject
                {
                    ["game.RigLink"] = new JsonObject { ["weight"] = 0.5 },
                },
            },
            new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = derivedHero.Raw,
                ["components"] = new JsonObject
                {
                    ["game.RigLink"] = new JsonObject { ["weight"] = 0.25 },
                },
            }));

        Assert.Equal(Entity.None, (Entity)app.World.Get(normalEnt, rigLink)!["target"]!);
        Assert.Equal(Entity.None, (Entity)app.World.Get(derivedHero, rigLink)!["target"]!);

        // 2. ComponentSnippet.Paste with omitted EntityRef field on both normal and derived entities.
        var normalEnt2 = app.World.Spawn(CoreComponents.SceneId.Init("normal_ent2"));
        const string snippetToml = """
            format = "icicle.components@1"

            [versions]
            "game.RigLink" = 1

            [components."game.RigLink"]
            weight = 0.75
            """;
        ComponentSnippet.Paste(app.World, [normalEnt2, derivedHero], snippetToml);
        Assert.Equal(Entity.None, (Entity)app.World.Get(normalEnt2, rigLink)!["target"]!);
        Assert.Equal(Entity.None, (Entity)app.World.Get(derivedHero, rigLink)!["target"]!);
        Assert.Equal(0.75f, (float)app.World.Get(derivedHero, rigLink)!["weight"]!);
        _ = inst;
    }

    [Fact]
    public async Task FoldedAddedEntitiesInsideNestedSceneInstancesSupportInPlaceEditsNestedSlicesAndTransitiveRevert()
    {
        var (reqBase, health, armor, _, _, _, _, _) = MakeTestComponents();

        const string shopToml = """
            id = "f400000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "counter"
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0
            """;

        const string zoneToml = """
            id = "f400000002"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "shop"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/shop.scene"
            """;

        const string outerToml = """
            id = "f400000003"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "zone"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/zone.scene"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/shop.scene"] = shopToml,
            ["assets/zone.scene"] = zoneToml,
            ["assets/outer.scene"] = outerToml,
        });
        var plugin = new PluginDefinition(
            "game.folded_added",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var outerHandle = app.Assets.Load("icicle.scene:assets/outer.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var initialOv = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Health"] = 1, ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["zone/shop/counter"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?> { ["game.Health"] = new JsonObject { ["hp"] = 75.0 } }),
            },
            removedEntities: [],
            addedEntities:
            [
                new SceneAddedEntity("mount", "zone/shop/counter", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 4 } }),
                new SceneAddedEntity("sight", "mount", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 8 } }),
            ]);

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("root"),
            SceneComponents.SceneInstance.Init(("scene", outerHandle)),
            SceneComponents.SceneOverrides.Init(initialOv));
        app.Step(1.0 / 60.0); // spawns zone
        app.Step(1.0 / 60.0); // spawns zone/shop
        app.Step(1.0 / 60.0); // spawns zone/shop/{counter,mount,sight}

        var counter = app.World.FindBySceneId("root/zone/shop/counter")!.Value;
        var mount = app.World.FindBySceneId("root/zone/shop/mount")!.Value;
        var sight = app.World.FindBySceneId("root/zone/shop/sight")!.Value;
        var shopInst = app.World.FindBySceneId("root/zone/shop")!.Value;
        Assert.Equal(4, (int)app.World.Get(mount, armor)!["value"]!);
        Assert.Equal(8, (int)app.World.Get(sight, armor)!["value"]!);

        // (a) Editing folded addedEntity `mount` updates AddedEntities in-place (not Entities) and survives reload.
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = mount.Raw,
                ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 19 } },
            }));
        var ovAfterMountEdit = app.World.GetObject<SceneOverrideSet>(root, SceneComponents.SceneOverrides)!;
        Assert.False(ovAfterMountEdit.Entities.ContainsKey("zone/shop/mount"));
        var mountAdded = Assert.Single(ovAfterMountEdit.AddedEntities, static a => a.Id == "mount");
        Assert.Equal(19, mountAdded.Components["game.Armor"]!["value"]!.GetValue<int>());

        // Reload outer scene -> mount edit survives!
        app.Assets.Reload("icicle.scene:assets/outer.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        counter = app.World.FindBySceneId("root/zone/shop/counter")!.Value;
        mount = app.World.FindBySceneId("root/zone/shop/mount")!.Value;
        sight = app.World.FindBySceneId("root/zone/shop/sight")!.Value;
        shopInst = app.World.FindBySceneId("root/zone/shop")!.Value;
        Assert.Equal(19, (int)app.World.Get(mount, armor)!["value"]!);
        Assert.Equal(8, (int)app.World.Get(sight, armor)!["value"]!);

        // (b) Editing sibling `counter` preserves BOTH `mount` AND `sight` inside `zone/shop`'s nested overrides!
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = counter.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 66.0 } },
            }));
        var shopOv = app.World.GetObject<SceneOverrideSet>(shopInst, SceneComponents.SceneOverrides)!;
        Assert.Contains(shopOv.AddedEntities, static a => a.Id == "mount");
        Assert.Contains(shopOv.AddedEntities, static a => a.Id == "sight");

        // Reloading shop.scene independently must keep BOTH mount and sight alive!
        app.Assets.Reload("icicle.scene:assets/shop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        Assert.Equal(19, (int)app.World.Get(app.World.FindBySceneId("root/zone/shop/mount")!.Value, armor)!["value"]!);
        Assert.Equal(8, (int)app.World.Get(app.World.FindBySceneId("root/zone/shop/sight")!.Value, armor)!["value"]!);

        // (c) Reverting `zone/shop/counter` transitively extracts BOTH `mount` and `sight` without throwing `missing entity "mount"`!
        var revertRes = SceneOverrides.Revert(app.World, root, "zone/shop/counter", null, null);
        Assert.True(revertRes.Changed);
        Assert.False(!revertRes.Overrides.IsEmpty);
        Assert.Null(app.World.FindBySceneId("root/zone/shop/mount"));
        Assert.Null(app.World.FindBySceneId("root/zone/shop/sight"));
        Assert.Equal(50f, (float)app.World.Get(app.World.FindBySceneId("root/zone/shop/counter")!.Value, health)!["hp"]!);

        // Also test reverting `zone/shop` directly on a fresh override set containing mount -> sight!
        SceneOverrides.SetStructural(app.World, root, new SceneOverrides.StructuralEdit(Overrides: initialOv));
        Assert.NotNull(app.World.FindBySceneId("root/zone/shop/sight"));
        var revertShop = SceneOverrides.Revert(app.World, root, "zone/shop", null, null);
        Assert.True(revertShop.Changed);
        Assert.False(!revertShop.Overrides.IsEmpty);
        Assert.Null(app.World.FindBySceneId("root/zone/shop/mount"));
        Assert.Null(app.World.FindBySceneId("root/zone/shop/sight"));
    }

    [Fact]
    public async Task DespawningSceneInstancesViaWorldCommandsOrApplyDropsLedgerCountToZero()
    {
        var (reqBase, health, _, _, _, _, _, _) = MakeTestComponents();

        const string propToml = """
            id = "f500000001"
            format = "icicle.scene@1"

            [components]
            "icicle.ChildOf" = 1
            "game.Health" = 1

            [[entities]]
            id = "body"
            [entities.components."game.Health"]
            hp = 40.0

            [[entities]]
            id = "turret"
            [entities.components."icicle.ChildOf"]
            parent = "body"
            [entities.components."game.Health"]
            hp = 20.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = propToml,
        });
        var plugin = new PluginDefinition(
            "game.ledger_vacate",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var inst1 = app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", propHandle)));
        var inst2 = app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", propHandle)));
        var inst3 = app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", propHandle)));
        app.Step(1.0 / 60.0);

        var ledger = SceneInstanceLedger.For(app.World);
        Assert.Equal(6, ledger.Count);

        // 1. Direct world.Despawn removes all derived subtree members immediately in O(1) per vacated entity.
        app.World.Despawn(inst1);
        Assert.Equal(4, ledger.Count);

        // 2. Commands.Despawn removes all derived subtree members on Replay.
        var cmd = new Commands();
        cmd.Despawn(inst2);
        cmd.Replay(app.World);
        Assert.Equal(2, ledger.Count);

        // 3. world.apply despawn removes all remaining derived subtree members.
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "despawn",
                ["entity"] = inst3.Raw,
            }));
        Assert.Equal(0, ledger.Count);
    }

    [Fact]
    public async Task FailedSceneInstanceRecoversOnOverrideFixAndNestedRespawnFailureRollsBackLiveWorld()
    {
        var (reqBase, health, armor, _, _, _, _, _) = MakeTestComponents();

        const string innerAToml = """
            id = "r700000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "unit"
            [entities.components."game.Health"]
            hp = 60.0
            maxHp = 100.0
            """;

        const string innerBToml = """
            id = "r700000002"
            format = "icicle.scene@1"

            [components]
            "game.Base" = 1
            "game.Armor" = 1

            [[entities]]
            id = "unit"
            [entities.components."game.Base"]
            flag = 1
            [entities.components."game.Armor"]
            value = 12
            """;

        const string outerToml = """
            id = "r700000003"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "child"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/inner_a.scene"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/inner_a.scene"] = innerAToml,
            ["assets/inner_b.scene"] = innerBToml,
            ["assets/outer.scene"] = outerToml,
        });
        var plugin = new PluginDefinition(
            "game.recover_rollback",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();

        var innerAHandle = app.Assets.Load("icicle.scene:assets/inner_a.scene");
        _ = app.Assets.Load("icicle.scene:assets/inner_b.scene");
        var outerHandle = app.Assets.Load("icicle.scene:assets/outer.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // Part A1: Failed SceneInstance (spawn == 0u) recovers immediately on Revert.
        var badOv = new SceneOverrideSet(
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["unit"] = new SceneEntityOverride(remove: ["game.Base"]),
            });
        var failed1 = app.World.Spawn(
            CoreComponents.SceneId.Init("failed_1"),
            SceneComponents.SceneInstance.Init(("scene", innerAHandle)),
            SceneComponents.SceneOverrides.Init(badOv));
        app.Step(1.0 / 60.0);
        Assert.Equal(0u, (uint)app.World.Get(failed1, SceneComponents.SpawnedScene)!["spawn"]!);
        Assert.Equal("unavailable", SceneCodec.GetSceneInstanceState(app.World, failed1)!.State);

        SceneOverrides.Revert(app.World, failed1, null, null, null);
        Assert.NotEqual(0u, (uint)app.World.Get(failed1, SceneComponents.SpawnedScene)!["spawn"]!);
        Assert.Equal("ready", SceneCodec.GetSceneInstanceState(app.World, failed1)!.State);
        Assert.NotNull(app.World.FindBySceneId("failed_1/unit"));

        // Part A2: Failed SceneInstance (spawn == 0u) recovers immediately on SetStructural.
        var failed2 = app.World.Spawn(
            CoreComponents.SceneId.Init("failed_2"),
            SceneComponents.SceneInstance.Init(("scene", innerAHandle)),
            SceneComponents.SceneOverrides.Init(badOv));
        app.Step(1.0 / 60.0);
        Assert.Equal(0u, (uint)app.World.Get(failed2, SceneComponents.SpawnedScene)!["spawn"]!);

        var goodFixOv = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Health"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["unit"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?> { ["game.Health"] = new JsonObject { ["hp"] = 77.0 } }),
            });
        SceneOverrides.SetStructural(app.World, failed2, new SceneOverrides.StructuralEdit(Overrides: goodFixOv));
        Assert.NotEqual(0u, (uint)app.World.Get(failed2, SceneComponents.SpawnedScene)!["spawn"]!);
        Assert.Equal("ready", SceneCodec.GetSceneInstanceState(app.World, failed2)!.State);
        Assert.Equal(77f, (float)app.World.Get(app.World.FindBySceneId("failed_2/unit")!.Value, health)!["hp"]!);

        // Part B1: Nested TryRespawnSceneInstance failure in SetStructural rolls back BOTH overrides AND live world!
        var outerValidOv = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Health"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["child/unit"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?> { ["game.Health"] = new JsonObject { ["hp"] = 88.0 } }),
            });
        var outerInst = app.World.Spawn(
            CoreComponents.SceneId.Init("outer_rb"),
            SceneComponents.SceneInstance.Init(("scene", outerHandle)),
            SceneComponents.SceneOverrides.Init(outerValidOv));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal(88f, (float)app.World.Get(app.World.FindBySceneId("outer_rb/child/unit")!.Value, health)!["hp"]!);

        var invalidNestedOv = new SceneOverrideSet(
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["child/unit"] = new SceneEntityOverride(remove: ["game.Base"]),
            });
        var setErr = Assert.Throws<IcicleError>(() => SceneOverrides.SetStructural(app.World, outerInst, new SceneOverrides.StructuralEdit(Overrides: invalidNestedOv)));
        Assert.Equal(IcicleErrorCodes.InvalidParams, setErr.Code);

        // Live world must NOT be half-replaced: outer_rb/child/unit must still exist with hp = 88!
        var rolledBackUnit = app.World.FindBySceneId("outer_rb/child/unit");
        Assert.True(rolledBackUnit.HasValue, "Nested respawn failure must restore live nested children.");
        Assert.Equal(88f, (float)app.World.Get(rolledBackUnit.Value, health)!["hp"]!);
        Assert.Equal(outerValidOv.ContentHash, app.World.GetObject<SceneOverrideSet>(outerInst, SceneComponents.SceneOverrides)!.ContentHash);

        // Part B2: Nested TryRespawnSceneInstance failure in Revert rolls back BOTH overrides AND live world!
        var swapToInnerBOv = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["icicle.SceneInstance"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["child"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/inner_b.scene" },
                    }),
                ["child/unit"] = new SceneEntityOverride(remove: ["game.Base"]),
            });
        SceneOverrides.SetStructural(app.World, outerInst, new SceneOverrides.StructuralEdit(Overrides: swapToInnerBOv));
        var swapPriorHash = app.World.GetObject<SceneOverrideSet>(outerInst, SceneComponents.SceneOverrides)!.ContentHash;
        var unitB = app.World.FindBySceneId("outer_rb/child/unit")!.Value;
        Assert.Equal(12, (int)app.World.Get(unitB, armor)!["value"]!);
        Assert.Null(app.World.Get(unitB, reqBase));

        // Reverting only child's SceneInstance switches back to inner_a (which has game.Health requiring game.Base)
        // while keeping child/unit's remove=["game.Base"], causing nested TryRespawnSceneInstance to fail -> must roll back cleanly!
        var revErr = Assert.Throws<IcicleError>(() => SceneOverrides.Revert(app.World, outerInst, "child", "icicle.SceneInstance", null));
        Assert.Equal(IcicleErrorCodes.InvalidParams, revErr.Code);

        var restoredUnitB = app.World.FindBySceneId("outer_rb/child/unit");
        Assert.True(restoredUnitB.HasValue, "Revert nested respawn failure must restore prior nested SceneInstance children.");
        Assert.Equal(12, (int)app.World.Get(restoredUnitB.Value, armor)!["value"]!);
        Assert.Null(app.World.Get(restoredUnitB.Value, reqBase));
        Assert.Equal(swapPriorHash, app.World.GetObject<SceneOverrideSet>(outerInst, SceneComponents.SceneOverrides)!.ContentHash);
    }

    [Theory]
    [InlineData("w")]
    [InlineData(null)]
    public async Task StructuralEditThatCannotRespawnTheInstanceAsBeforeReportsBothErrors(string? removeEntity)
    {
        var (reqBase, health, armor, _, _, _, _, _) = MakeTestComponents();

        const string innerArmored = """
            id = "r800000001"
            format = "icicle.scene@1"

            [components]
            "game.Base" = 1
            "game.Armor" = 1

            [[entities]]
            id = "unit"
            [entities.components."game.Base"]
            flag = 1
            [entities.components."game.Armor"]
            value = 12
            """;

        // Health requires Base, so the instance's "remove Base" override no longer applies to this version.
        const string innerHealthy = """
            id = "r800000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "unit"
            [entities.components."game.Health"]
            hp = 60.0
            """;

        const string outerToml = """
            id = "r800000002"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1
            "game.Armor" = 1

            [[entities]]
            id = "child"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/inner.scene"

            [[entities]]
            id = "w"
            [entities.components."game.Armor"]
            value = 1
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/inner.scene"] = innerArmored,
            ["assets/outer.scene"] = outerToml,
        });
        var plugin = new PluginDefinition("game.restore_fails", requires: [InspectionPlugin.Instance], register: [reqBase, health, armor, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var outerHandle = app.Assets.Load("icicle.scene:assets/outer.scene");
        _ = app.Assets.Load("icicle.scene:assets/inner.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var prior = new SceneOverrideSet(
            entities: new Dictionary<string, SceneEntityOverride> { ["child/unit"] = new SceneEntityOverride(remove: ["game.Base"]) });
        var outer = app.World.Spawn(
            CoreComponents.SceneId.Init("outer"),
            SceneComponents.SceneInstance.Init(("scene", outerHandle)),
            SceneComponents.SceneOverrides.Init(prior));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal(12, (int)app.World.Get(app.World.FindBySceneId("outer/child/unit")!.Value, armor)!["value"]!);

        // The nested Scene changes under the instance before it respawns.
        src.SetText("assets/inner.scene", innerHealthy);
        app.Assets.Reload("icicle.scene:assets/inner.scene");
        await app.Assets.SettledAsync();
        app.Assets.ApplyPending();

        // Removing an added Entity that does not exist leaves the overrides as they were, yet still respawns.
        var edit = removeEntity is not null
            ? new SceneOverrides.StructuralEdit(RemoveEntity: removeEntity)
            : new SceneOverrides.StructuralEdit(RemoveAddedEntity: "none");
        var error = Assert.Throws<IcicleError>(() => SceneOverrides.SetStructural(app.World, outer, edit));

        Assert.Equal(IcicleErrorCodes.BadState, error.Code);
        Assert.Contains("could not respawn", error.Message, StringComparison.Ordinal);
        Assert.Contains($"Scene Instance {outer} is left unspawned", error.Message, StringComparison.Ordinal);
        Assert.Equal(outer.Raw, error.Data!["entity"]!.GetValue<ulong>());
        Assert.Equal(prior.ContentHash, app.World.GetObject<SceneOverrideSet>(outer, SceneComponents.SceneOverrides)!.ContentHash);
        Assert.Equal(0u, (uint)app.World.Get(outer, SceneComponents.SpawnedScene)!["spawn"]!);
        Assert.Null(app.World.FindBySceneId("outer/child"));

        // Like an instance that could not spawn at load, it spawns from its previous overrides once a Scene loads.
        src.SetText("assets/inner.scene", innerArmored);
        app.Assets.Reload("icicle.scene:assets/inner.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        var unit = app.World.FindBySceneId("outer/child/unit")!.Value;
        Assert.Equal(12, (int)app.World.Get(unit, armor)!["value"]!);
        Assert.Null(app.World.Get(unit, reqBase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuralEditWhoseRestoreFindsANestedSceneLoadingLeavesTheInstanceUnspawnedAndReportsIt(bool asWorldOpBatch)
    {
        var (reqBase, health, armor, _, _, _, _, _) = MakeTestComponents();

        // Health requires Base, so removing Base from "child/unit" fails once the instance respawns.
        const string innerToml = """
            id = "r810000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "unit"
            [entities.components."game.Health"]
            hp = 60.0
            """;

        const string armToml = """
            id = "r810000002"
            format = "icicle.scene@1"

            [components]
            "game.Armor" = 1

            [[entities]]
            id = "gun"
            [entities.components."game.Armor"]
            value = 1
            """;

        // "rig" adds "sight" under its "gun", so overrides that fold into "rig" look "gun" up in arm.scene.
        var outerJson = new JsonObject
        {
            ["format"] = "icicle.scene@1",
            ["components"] = new JsonObject { ["icicle.SceneInstance"] = 1, ["icicle.SceneOverrides"] = 1 },
            ["entities"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "child",
                    ["components"] = new JsonObject { ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/inner.scene" } },
                },
                new JsonObject
                {
                    ["id"] = "rig",
                    ["components"] = new JsonObject
                    {
                        ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:held/arm.scene" },
                        ["icicle.SceneOverrides"] = new SceneOverrideSet(
                            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
                            addedEntities: [new SceneAddedEntity("sight", "gun", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 4 } })]).ToJson(),
                    },
                }),
        };

        var mem = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/inner.scene"] = innerToml,
            ["assets/outer.scene"] = outerJson.ToJsonString(),
        });
        var held = new HeldReadSource(MemoryAssetSource.FromText("game.held", new Dictionary<string, string> { ["arm.scene"] = armToml }, prefix: "held/"));
        var plugin = new PluginDefinition("game.restore_not_ready", requires: [InspectionPlugin.Instance], register: [reqBase, health, armor, mem, held]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var outerHandle = app.Assets.Load("icicle.scene:assets/outer.scene");
        _ = app.Assets.Load("icicle.scene:assets/inner.scene");
        _ = app.Assets.Load("icicle.scene:held/arm.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var prior = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["rig/gun"] = new SceneEntityOverride(set: new Dictionary<string, JsonNode?> { ["game.Armor"] = new JsonObject { ["value"] = 3 } }),
            });
        var outer = app.World.Spawn(
            CoreComponents.SceneId.Init("outer"),
            SceneComponents.SceneInstance.Init(("scene", outerHandle)),
            SceneComponents.SceneOverrides.Init(prior));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal(3, (int)app.World.Get(app.World.FindBySceneId("outer/rig/gun")!.Value, armor)!["value"]!);

        // arm.scene loads again and is held there, so the previous overrides cannot be planned.
        Assert.True(app.Assets.Release("icicle.scene:held/arm.scene"));
        app.Assets.ApplyPending();
        var release = held.HoldNextRead();
        app.Assets.Reload("icicle.scene:held/arm.scene");
        Assert.Equal(AssetState.Loading, app.Assets.GetInfo("icicle.scene:held/arm.scene")!.State);

        var edit = new SceneOverrideSet(
            entities: new Dictionary<string, SceneEntityOverride> { ["child/unit"] = new SceneEntityOverride(remove: ["game.Base"]) });
        var error = asWorldOpBatch
            ? await Assert.ThrowsAsync<IcicleError>(() => new ProtocolClient(app.Inspection!.CreateHandler()).ApplyWorldOpsAsync(new JsonArray(new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = outer.Raw,
                ["components"] = new JsonObject { ["icicle.SceneOverrides"] = edit.ToJson() },
            })))
            : Assert.Throws<IcicleError>(() => SceneOverrides.SetStructural(app.World, outer, new SceneOverrides.StructuralEdit(Overrides: edit)));

        Assert.Equal(IcicleErrorCodes.BadState, error.Code);
        Assert.Contains($"Scene Instance {outer} is left unspawned", error.Message, StringComparison.Ordinal);
        Assert.Equal(outer.Raw, error.Data!["entity"]!.GetValue<ulong>());
        Assert.Equal(prior.ContentHash, app.World.GetObject<SceneOverrideSet>(outer, SceneComponents.SceneOverrides)!.ContentHash);
        Assert.Equal(0u, (uint)app.World.Get(outer, SceneComponents.SpawnedScene)!["spawn"]!);
        Assert.Empty(app.World.Children(outer));

        release.SetResult();
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal(3, (int)app.World.Get(app.World.FindBySceneId("outer/rig/gun")!.Value, armor)!["value"]!);
    }

    [Fact]
    public async Task ApplyToSourceCommitsReloadedSceneImmediatelyPreventingSameStepPhantomOverrides()
    {
        var (reqBase, health, _, _, _, _, _, _) = MakeTestComponents();

        const string propToml = """
            id = "a800000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"
            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0
            """;

        var writableSrc = MemoryAssetSource.FromText("game.writable", new Dictionary<string, string>
        {
            ["assets/prop.scene"] = propToml,
        });
        var plugin = new PluginDefinition(
            "game.apply_commit",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, writableSrc]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var instA = app.World.Spawn(
            CoreComponents.SceneId.Init("inst_a"),
            SceneComponents.SceneInstance.Init(("scene", propHandle)));
        var instB = app.World.Spawn(
            CoreComponents.SceneId.Init("inst_b"),
            SceneComponents.SceneInstance.Init(("scene", propHandle)));
        app.Step(1.0 / 60.0);

        var hullA = app.World.FindBySceneId("inst_a/hull")!.Value;
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = hullA.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 35.0 } },
            }));

        var applied = await SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), instA, null, null);
        Assert.True(applied.Applied);
        Assert.False(applied.HasOverrides);

        // Immediate follow-up edit BEFORE the next Step() must diff against the NEW base (hp=35),
        // so mutating maxHp=200 records ONLY maxHp and NEVER a phantom hp=35 override!
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = hullA.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["maxHp"] = 200.0 } },
            }));
        var ovAfter = app.World.GetObject<SceneOverrideSet>(instA, SceneComponents.SceneOverrides)!;
        var healthDiff = (JsonObject)ovAfter.Entities["hull"].Set["game.Health"]!;
        Assert.False(healthDiff.ContainsKey("hp"), "Stale base window must not record phantom hp override.");
        Assert.Equal(200.0, healthDiff["maxHp"]!.GetValue<double>());

        // Next Step must still deliver AssetEvent(reloaded) so sibling instB refreshes to hp=35!
        app.Step(1.0 / 60.0);
        var hullB = app.World.FindBySceneId("inst_b/hull")!.Value;
        Assert.Equal(35f, (float)app.World.Get(hullB, health)!["hp"]!);
        _ = instB;
    }

    /// <summary>
    /// A writable source whose next read, once held, waits until the test releases it, or once armed fails.
    /// <see cref="Written"/> runs after each write, before the write returns.
    /// </summary>
    private sealed class HeldReadSource(MemoryAssetSource inner) : IAssetSource
    {
        private TaskCompletionSource? _release;
        private Exception? _fail;
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? Written { get; set; }
        public string Id => inner.Id;
        public string Prefix => inner.Prefix;
        public bool CanWrite => inner.CanWrite;

        public TaskCompletionSource HoldNextRead() =>
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void FailNextRead(Exception error) => _fail = error;

        public async Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _fail, null) is { } error) throw error;
            if (Interlocked.Exchange(ref _release, null) is { } release)
            {
                Reading.SetResult();
                await release.Task;
            }
            return await inner.ReadAsync(relativePath, cancellationToken);
        }

        public async Task WriteAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(relativePath, bytes, cancellationToken);
            Written?.Invoke();
        }
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings) => inner.GetIds(authoredEndings);
    }

    [Fact]
    public async Task ApplyToSourceThatResumesAfterDisposalBeganFailsWithBadStateAndWritesNothing()
    {
        var (reqBase, health, _, _, _, _, _, _) = MakeTestComponents();
        const string propToml = """
            id = "a800000002"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "hull"
            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0
            """;
        var files = MemoryAssetSource.FromText("game.writable", new Dictionary<string, string> { ["assets/prop.scene"] = propToml });
        var source = new HeldReadSource(files);
        // Disposal has begun but released nothing while this Plugin's dispose waits.
        var holdDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new PluginDefinition(
            "game.apply_held",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, source],
            dispose: (_, _) => new ValueTask(holdDisposal.Task));
        var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        var inst = app.World.Spawn(CoreComponents.SceneId.Init("inst"), SceneComponents.SceneInstance.Init(("scene", propHandle)));
        app.Step(1.0 / 60.0);
        var hull = app.World.FindBySceneId("inst/hull")!.Value;
        await client.ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = "mutate",
            ["entity"] = hull.Raw,
            ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 35.0 } },
        }));

        var release = source.HoldNextRead();
        var call = client.CallAsync("scene.instance_apply_to_source", new JsonObject { ["entity"] = inst.Raw });
        await source.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var disposing = app.DisposeAsync().AsTask();
        release.SetResult();
        var err = await Assert.ThrowsAsync<IcicleError>(() => call);
        var text = Encoding.UTF8.GetString(await files.ReadAsync("assets/prop.scene"));
        var overrides = app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides);
        holdDisposal.SetResult();
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(IcicleErrorCodes.BadState, err.Code);
        Assert.Equal(propToml, text);
        Assert.False(overrides is null || overrides.IsEmpty);
    }

    private static readonly ComponentDefinition Label = ComponentDefinition.DefineObject<string>(
        "game.Label", serializer: new ValueSerializer<string>(static s => JsonNode.Parse(s), static json => json!.ToJsonString()));

    private sealed record HeldApply(App App, ProtocolClient Client, HeldReadSource Source, MemoryAssetSource Files, Entity Inst, ComponentDefinition Health);

    /// <summary>Instance "inst" of writable assets/prop.scene ("hull", and "deck" with a Label), with an override of hull's hp to 35.</summary>
    private static async Task<HeldApply> StartHeldApplyAsync(string plugin, Task? holdDisposal = null)
    {
        var (reqBase, health, _, _, _, _, _, _) = MakeTestComponents();
        const string propToml = """
            id = "a800000003"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1
            "game.Label" = 1

            [[entities]]
            id = "hull"
            [entities.components."game.Health"]
            hp = 80.0
            maxHp = 120.0

            [[entities]]
            id = "deck"
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 120.0
            [entities.components."game.Label"]
            text = "a"
            by = "ann"
            """;
        var files = MemoryAssetSource.FromText("game.writable", new Dictionary<string, string> { ["assets/prop.scene"] = propToml });
        var source = new HeldReadSource(files);
        var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition(
                plugin,
                requires: [InspectionPlugin.Instance],
                register: [reqBase, health, Label, source],
                dispose: holdDisposal is null ? null : (_, _) => new ValueTask(holdDisposal))],
            Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var propHandle = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        var inst = app.World.Spawn(CoreComponents.SceneId.Init("inst"), SceneComponents.SceneInstance.Init(("scene", propHandle)));
        app.Step(1.0 / 60.0);
        await MutateHpAsync(client, app.World.FindBySceneId("inst/hull")!.Value, 35.0);
        return new HeldApply(app, client, source, files, inst, health);
    }

    private static Task MutateHpAsync(ProtocolClient client, Entity entity, double hp) =>
        client.ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = "mutate",
            ["entity"] = entity.Raw,
            ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = hp } },
        }));

    [Fact]
    public async Task ApplyToSourceWhoseReloadFailsReportsTheWriteAndClearsTheOverridesTheFileNowHolds()
    {
        var f = await StartHeldApplyAsync("game.apply_reload_fails");
        await using var app = f.App;
        f.Source.Written = () => f.Source.FailNextRead(new IOException("the disk went away"));

        var err = await Assert.ThrowsAsync<IcicleError>(() => f.Client.CallAsync("scene.instance_apply_to_source", new JsonObject { ["entity"] = f.Inst.Raw }));

        Assert.Equal(IcicleErrorCodes.BadState, err.Code);
        Assert.Equal(
            "Wrote assets/prop.scene, but: Reloading icicle.scene:a800000003 failed: the disk went away; its applied overrides are now in the file.",
            err.Message);
        Assert.True(err.Data!["written"]!.GetValue<bool>());
        Assert.Equal("assets/prop.scene", err.Data["file"]!.GetValue<string>());
        Assert.Null(err.Path);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(f.Inst, SceneComponents.SceneOverrides));
        Assert.Contains("hp = 35", Encoding.UTF8.GetString(await f.Files.ReadAsync("assets/prop.scene")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyToSourceCanceledAfterItsWriteStillReloadsAndClearsTheAppliedOverrides()
    {
        var f = await StartHeldApplyAsync("game.apply_canceled");
        await using var app = f.App;
        TaskCompletionSource? release = null;
        f.Source.Written = () => release = f.Source.HoldNextRead();
        using var cts = new CancellationTokenSource();

        var call = SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, new InspectionConnection(CancellationToken: cts.Token)), f.Inst, null, null);
        await f.Source.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        release!.SetResult();
        var applied = await call.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(applied.Applied);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(f.Inst, SceneComponents.SceneOverrides));
        app.Step(1.0 / 60.0);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(f.Inst, SceneComponents.SceneOverrides));
        Assert.Equal(35f, (float)app.World.Get(app.World.FindBySceneId("inst/hull")!.Value, f.Health)!["hp"]!);
    }

    [Fact]
    public async Task ApplyToSourceKeepsAnOverrideEditMadeWhileItsWrittenSceneReloads()
    {
        var f = await StartHeldApplyAsync("game.apply_concurrent_edit");
        await using var app = f.App;
        TaskCompletionSource? release = null;
        f.Source.Written = () => release = f.Source.HoldNextRead();

        var call = f.Client.CallAsync("scene.instance_apply_to_source", new JsonObject { ["entity"] = f.Inst.Raw });
        await f.Source.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await MutateHpAsync(f.Client, app.World.FindBySceneId("inst/deck")!.Value, 20.0);
        await f.Client.ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = "mutate",
            ["entity"] = app.World.FindBySceneId("inst/hull")!.Value.Raw,
            ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["maxHp"] = 200.0 } },
        }));
        release!.SetResult();
        await call.WaitAsync(TimeSpan.FromSeconds(10));

        // Only what the file does not hold stays: hull's hp is written, its new maxHp is not.
        var left = app.World.GetObject<SceneOverrideSet>(f.Inst, SceneComponents.SceneOverrides)!;
        Assert.Equal(["deck", "hull"], left.Entities.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(20.0, ((JsonObject)left.Entities["deck"].Set["game.Health"]!)["hp"]!.GetValue<double>());
        var hull = (JsonObject)left.Entities["hull"].Set["game.Health"]!;
        Assert.Equal(["maxHp"], hull.Select(static kv => kv.Key));
        Assert.Equal(200.0, hull["maxHp"]!.GetValue<double>());
        var text = Encoding.UTF8.GetString(await f.Files.ReadAsync("assets/prop.scene"));
        Assert.Contains("hp = 35", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hp = 20", text, StringComparison.Ordinal);
        Assert.DoesNotContain("maxHp = 200", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyToSourceKeepsTheWholeObjectComponentThatWasEditedWhileItsWrittenSceneReloads()
    {
        var f = await StartHeldApplyAsync("game.apply_object_edit");
        await using var app = f.App;
        Task LabelAsync(string value) => f.Client.ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = "insert",
            ["entity"] = app.World.FindBySceneId("inst/deck")!.Value.Raw,
            ["components"] = new JsonObject { [Label.Id] = JsonNode.Parse(value) },
        }));
        await LabelAsync("""{"text": "b", "by": "ann"}""");
        TaskCompletionSource? release = null;
        f.Source.Written = () => release = f.Source.HoldNextRead();

        var call = f.Client.CallAsync("scene.instance_apply_to_source", new JsonObject { ["entity"] = f.Inst.Raw });
        await f.Source.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await LabelAsync("""{"text": "b", "by": "eve"}""");
        release!.SetResult();
        await call.WaitAsync(TimeSpan.FromSeconds(10));

        var left = app.World.GetObject<SceneOverrideSet>(f.Inst, SceneComponents.SceneOverrides)!;
        Assert.Equal("""{"by":"eve","text":"b"}""", left.Entities["deck"].Set[Label.Id]!.ToJsonString());
    }

    [Fact]
    public async Task ApplyToSourceWhoseAppIsBeingRebuiltAfterItsWriteReportsTheWrite()
    {
        var f = await StartHeldApplyAsync("game.apply_rebuilt");
        await using var app = f.App;
        var driver = AppDriver.Start(app, static _ => { }, new DriveOptions(Paused: true));
        TaskCompletionSource? release = null;
        f.Source.Written = () => release = f.Source.HoldNextRead();

        var call = f.Client.CallAsync("scene.instance_apply_to_source", new JsonObject { ["entity"] = f.Inst.Raw });
        await f.Source.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var rebuild = driver.Hold();
        release!.SetResult();
        var err = await Assert.ThrowsAsync<IcicleError>(() => call);

        Assert.Equal(IcicleErrorCodes.BadState, err.Code);
        Assert.Equal("Wrote assets/prop.scene, but: The App is being rebuilt, so a change to it now would be lost.", err.Message);
        Assert.True(err.Data!["written"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ApplyToSourceWhoseInstanceIsDeletedWhileItsWrittenSceneReloadsReportsTheWrite()
    {
        var f = await StartHeldApplyAsync("game.apply_instance_deleted");
        await using var app = f.App;
        TaskCompletionSource? release = null;
        f.Source.Written = () => release = f.Source.HoldNextRead();

        var call = f.Client.CallAsync("scene.instance_apply_to_source", new JsonObject { ["entity"] = f.Inst.Raw });
        await f.Source.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        app.World.Despawn(f.Inst);
        release!.SetResult();
        var err = await Assert.ThrowsAsync<IcicleError>(() => call);

        Assert.True(err.Data!["written"]!.GetValue<bool>());
        Assert.Equal("assets/prop.scene", err.Data["file"]!.GetValue<string>());
        Assert.Contains("hp = 35", Encoding.UTF8.GetString(await f.Files.ReadAsync("assets/prop.scene")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyToSourceThatResumesAfterItsWriteOnceDisposalBeganReportsTheWrite()
    {
        // Disposal has begun but released nothing while this Plugin's dispose waits.
        var holdDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = await StartHeldApplyAsync("game.apply_closed", holdDisposal.Task);
        TaskCompletionSource? release = null;
        f.Source.Written = () => release = f.Source.HoldNextRead();

        var call = f.Client.CallAsync("scene.instance_apply_to_source", new JsonObject { ["entity"] = f.Inst.Raw });
        await f.Source.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var disposing = f.App.DisposeAsync().AsTask();
        release!.SetResult();
        var err = await Assert.ThrowsAsync<IcicleError>(() => call);
        holdDisposal.SetResult();
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(IcicleErrorCodes.BadState, err.Code);
        Assert.Equal("Wrote assets/prop.scene, but: The App closed before the reload applied.", err.Message);
        Assert.True(err.Data!["written"]!.GetValue<bool>());
        Assert.Equal("assets/prop.scene", err.Data["file"]!.GetValue<string>());
        Assert.Contains("hp = 35", Encoding.UTF8.GetString(await f.Files.ReadAsync("assets/prop.scene")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RevertingRequiredComponentWhileOverrideAddedDependentRemainsResetsToDefaults()
    {
        var (_, _, armor, _, _, _, _, _) = MakeTestComponents();

        const string baseToml = """
            id = "s900000001"
            format = "icicle.scene@1"

            [components]
            "game.Armor" = 1

            [[entities]]
            id = "node"
            [entities.components."game.Armor"]
            value = 5
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/base.scene"] = baseToml,
        });
        var plugin = new PluginDefinition(
            "game.revert_req",
            requires: [VolumePlugin.Instance, InspectionPlugin.Instance],
            register: [armor, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var sceneHandle = app.Assets.Load("icicle.scene:assets/base.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", sceneHandle)));
        app.Step(1.0 / 60.0);

        var node = app.World.FindBySceneId("inst/node")!.Value;
        Assert.Null(app.World.Get(node, CoreComponents.Transform));

        // Add icicle.Volume (which requires icicle.Transform) AND customize icicle.Transform translation.
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = node.Raw,
                ["components"] = new JsonObject
                {
                    ["icicle.Volume"] = new JsonObject { ["radius"] = 3.0 },
                    ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(7.0, 8.0, 9.0) },
                },
            }));
        Assert.Equal(7f, ((float[])app.World.Get(node, CoreComponents.Transform)!["translation"]!)[0]);

        // Reverting icicle.Transform while override-added icicle.Volume remains must reset Transform to defaults (NOT throw RequiredBy!).
        var rev = SceneOverrides.Revert(app.World, inst, "node", "icicle.Transform", null);
        Assert.True(rev.Changed);
        Assert.NotNull(app.World.Get(node, VolumeComponents.Volume));
        var tf = app.World.Get(node, CoreComponents.Transform);
        Assert.NotNull(tf);
        Assert.Equal([0f, 0f, 0f], (float[])tf!["translation"]!);
    }

    [Fact]
    public async Task MultiEntityInPlaceRevertIsAtomicAndRollsBackOnError()
    {
        var (reqBase, health, _, _, _, _, _, _) = MakeTestComponents();

        // beta has out-of-bounds hp=99999 in base, masked at spawn time by inst's valid override beta.hp=90.
        const string baseToml = """
            id = "a900000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "alpha"
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0

            [[entities]]
            id = "beta"
            [entities.components."game.Health"]
            hp = 99999.0
            maxHp = 100.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/base.scene"] = baseToml,
        });
        var plugin = new PluginDefinition(
            "game.atomic_revert",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();

        var sceneHandle = app.Assets.Load("icicle.scene:assets/base.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var initialOv = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Health"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["alpha"] = new SceneEntityOverride(set: new Dictionary<string, JsonNode?> { ["game.Health"] = new JsonObject { ["hp"] = 80.0 } }),
                ["beta"] = new SceneEntityOverride(set: new Dictionary<string, JsonNode?> { ["game.Health"] = new JsonObject { ["hp"] = 90.0 } }),
            });
        var inst = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", sceneHandle)),
            SceneComponents.SceneOverrides.Init(initialOv));
        app.Step(1.0 / 60.0);

        var alpha = app.World.FindBySceneId("inst/alpha")!.Value;
        var beta = app.World.FindBySceneId("inst/beta")!.Value;
        Assert.Equal(80f, (float)app.World.Get(alpha, health)!["hp"]!);
        Assert.Equal(90f, (float)app.World.Get(beta, health)!["hp"]!);

        // Reverting all overrides fails when restoring beta (out-of-bounds base hp=99999).
        // Atomicity requires alpha to remain at hp=80 and inst's SceneOverrides to remain intact!
        var err = Assert.Throws<IcicleError>(() => SceneOverrides.Revert(app.World, inst, null, null, null));
        Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);
        Assert.Equal(80f, (float)app.World.Get(alpha, health)!["hp"]!);
        Assert.Equal(90f, (float)app.World.Get(beta, health)!["hp"]!);
        var keptOv = app.World.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides);
        Assert.NotNull(keptOv);
        Assert.Equal(initialOv.ContentHash, keptOv!.ContentHash);
    }

    [Fact]
    public async Task SiblingSceneVariantsSharingCommonBaseCanNestWhileTrueVariantCyclesRemainRejected()
    {
        var (reqBase, health, _, _, _, _, _, _) = MakeTestComponents();

        const string baseToml = """
            id = "sv10000001"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "game.Health" = 1

            [[entities]]
            id = "body"
            [entities.components."icicle.Transform"]
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0
            """;

        const string varBToml = """
            id = "sv10000002"
            format = "icicle.scene@1"
            base = "icicle.scene:sv10000001"

            [overrides.versions]
            "game.Health" = 1

            [overrides.entities.body.set."game.Health"]
            hp = 80.0
            """;

        const string varAToml = """
            id = "sv10000003"
            format = "icicle.scene@1"
            base = "icicle.scene:sv10000001"

            [components]
            "icicle.SceneInstance" = 1

            [overrides.versions]
            "game.Health" = 1

            [overrides.entities.body.set."game.Health"]
            hp = 60.0

            [[entities]]
            id = "nested_b"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:sv10000002"
            """;

        const string varSubAToml = """
            id = "sv10000004"
            format = "icicle.scene@1"
            base = "icicle.scene:sv10000001"

            [components]
            "icicle.Transform" = 1
            "icicle.SubScene" = 1

            [[entities]]
            id = "nested_sub_b"
            [entities.components."icicle.Transform"]
            [entities.components."icicle.SubScene"]
            scene = "icicle.scene:sv10000002"
            loadRadius = 100.0
            unloadRadius = 120.0
            """;

        const string varContainsBaseToml = """
            id = "sv10000005"
            format = "icicle.scene@1"
            base = "icicle.scene:sv10000001"

            [components]
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "loop_base"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:sv10000001"
            """;

        const string baseContainsVarToml = """
            id = "sv10000006"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "loop_var"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:sv10000007"
            """;

        const string varOfBaseContainsVarToml = """
            id = "sv10000007"
            format = "icicle.scene@1"
            base = "icicle.scene:sv10000006"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/base.scene"] = baseToml,
            ["assets/var_b.scene"] = varBToml,
            ["assets/var_a.scene"] = varAToml,
            ["assets/var_sub_a.scene"] = varSubAToml,
            ["assets/var_contains_base.scene"] = varContainsBaseToml,
            ["assets/base_contains_var.scene"] = baseContainsVarToml,
            ["assets/var_of_base.scene"] = varOfBaseContainsVarToml,
        });
        var plugin = new PluginDefinition(
            "game.sibling_variants",
            requires: [WorldStreamingPlugin.Instance],
            register: [reqBase, health, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();

        var varAHandle = app.Assets.Load("icicle.scene:sv10000003");
        var varContainsBaseHandle = app.Assets.Load("icicle.scene:sv10000005");
        var baseContainsVarHandle = app.Assets.Load("icicle.scene:sv10000006");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // 1. Sibling SceneInstance nesting (VarA(base=Base) -> VarB(base=Base)) MUST succeed!
        var instA = app.World.Spawn(
            CoreComponents.SceneId.Init("inst_a"),
            SceneComponents.SceneInstance.Init(("scene", varAHandle)));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal("ready", SceneCodec.GetSceneInstanceState(app.World, instA)!.State);
        Assert.Equal(60f, (float)app.World.Get(app.World.FindBySceneId("inst_a/body")!.Value, health)!["hp"]!);
        var nestedBBody = app.World.FindBySceneId("inst_a/nested_b/body");
        Assert.True(nestedBBody.HasValue, "Sibling Scene Variant VarB inside VarA must spawn cleanly.");
        Assert.Equal(80f, (float)app.World.Get(nestedBBody.Value, health)!["hp"]!);

        // 2. Sibling SubScene nesting (SubScene(VarSubA(base=Base)) -> SubScene(VarB(base=Base))) MUST succeed!
        _ = app.World.Spawn(
            CoreComponents.Transform.Init(),
            WorldStreamingComponents.StreamingSource.Init());
        var subA = app.World.Spawn(
            CoreComponents.SceneId.Init("sub_a"),
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:sv10000004"),
                ("loadRadius", 50f),
                ("unloadRadius", 65f)));
        for (var i = 0; i < 8; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(subA, WorldStreamingComponents.SubSceneState)!["state"]);
        var nestedSubB = app.World.FindBySceneId("sub_a/nested_sub_b")!.Value;
        Assert.Equal("loaded", app.World.Get(nestedSubB, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(80f, (float)app.World.Get(app.World.FindBySceneId("sub_a/nested_sub_b/body")!.Value, health)!["hp"]!);

        // 3. True cycles (Var(base=Base) -> Base AND Base -> Var(base=Base)) MUST still be rejected!
        var cyclic1 = app.World.Spawn(
            CoreComponents.SceneId.Init("cyc_1"),
            SceneComponents.SceneInstance.Init(("scene", varContainsBaseHandle)));
        var cyclic2 = app.World.Spawn(
            CoreComponents.SceneId.Init("cyc_2"),
            SceneComponents.SceneInstance.Init(("scene", baseContainsVarHandle)));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal("unavailable", SceneCodec.GetSceneInstanceState(app.World, cyclic1)!.State);
        Assert.Equal("unavailable", SceneCodec.GetSceneInstanceState(app.World, cyclic2)!.State);
    }

    [Fact]
    public async Task HashCanonicalizationIsNonThrowingAndVariantApplyTrimsDefaultPodFields()
    {
        var (reqBase, health, armor, _, render, _, _, _) = MakeTestComponents();
        var matKind = MakeMaterialKind();

        const string baseToml = """
            id = "h400000001"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "game.Health" = 1

            [[entities]]
            id = "body"
            [entities.components."icicle.Transform"]
            translation = [0.0, 0.0, 0.0]
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0
            """;

        const string variantToml = """
            id = "h400000002"
            format = "icicle.scene@1"
            base = "icicle.scene:h400000001"

            [components]
            "icicle.Transform" = 1

            [[entities]]
            id = "extra"
            [entities.components."icicle.Transform"]
            translation = [1.0, 0.0, 0.0]
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/paint.material"] = "id = \"m400000001\"\ncolor = \"cyan\"\n",
            ["assets/base.scene"] = baseToml,
            ["assets/variant.scene"] = variantToml,
        });
        var plugin = new PluginDefinition(
            "game.hash_trim",
            requires: [TransformPlugin.Instance, InspectionPlugin.Instance],
            register: [matKind, reqBase, health, armor, render, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        // 1. ComponentMap is cached per IRegistry (same reference across calls).
        var map1 = SceneOverrides.BuildComponentMap(app.World.Registry);
        var map2 = SceneOverrides.BuildComponentMap(app.World.Registry);
        Assert.Same(map1, map2);

        // 2. ToCanonicalJsonForHash & WorldHasher.Compute must NOT throw on an unknown/unregistered component inside overrides!
        var unknownCompOv = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.UnregisteredComp"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["body"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["game.UnregisteredComp"] = new JsonObject { ["foo"] = 42 },
                    }),
            });
        var holder = app.World.Spawn(SceneComponents.SceneOverrides.Init(unknownCompOv));
        var hashResult = WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash);
        Assert.False(string.IsNullOrEmpty(hashResult.Hash));
        app.World.Despawn(holder);

        // 3. ApplyToSourceDocument on a Scene Variant must trim default POD fields (e.g. default rotation/scale on Transform)!
        var varHandle = app.Assets.Load("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var varInst = app.World.Spawn(
            CoreComponents.SceneId.Init("vinst"),
            SceneComponents.SceneInstance.Init(("scene", varHandle)));
        app.Step(1.0 / 60.0);
        var extra = app.World.FindBySceneId("vinst/extra")!.Value;

        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = extra.Raw,
                ["components"] = new JsonObject
                {
                    ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(3.0, 0.0, 0.0) },
                },
            }));

        var applied = await SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), varInst, null, null);
        Assert.True(applied.Applied);
        Assert.True(src.TryGetText("assets/variant.scene", out var savedVariantToml));
        var savedVariantDoc = SceneCodec.ParseRaw(savedVariantToml);
        var savedExtra = savedVariantDoc["entities"]!.AsArray()
            .OfType<JsonObject>()
            .Single(static e => e["id"]!.GetValue<string>() == "extra");
        var savedTf = savedExtra["components"]!["icicle.Transform"]!.AsObject();
        Assert.True(savedTf.ContainsKey("translation"));
        Assert.False(savedTf.ContainsKey("rotation"), "Variant apply-to-source must trim default rotation field.");
        Assert.False(savedTf.ContainsKey("scale"), "Variant apply-to-source must trim default scale field.");
    }

    [Fact]
    public async Task VariantApplyToSourceOnInheritedEntityPreservesUnmigratedFieldsOnUntouchedOwnEntities()
    {
        var (reqBase, health, _, _, _, _, _, _) = MakeTestComponents();
        var stats = ComponentDefinition.Define(
            "game.Stats",
            ComponentSchema.Create(("hp", FieldSchema.F32.Default(100f))),
            version: 2,
            migrations: new Dictionary<int, Func<JsonNode?, JsonNode?>>
            {
                [1] = static old => new JsonObject
                {
                    ["hp"] = ((JsonObject)old!)["old_hp"]!.GetValue<double>() * 2.0,
                },
            });

        const string baseToml = """
            id = "vm10000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "body"
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0
            """;

        const string variantToml = """
            id = "vm10000002"
            format = "icicle.scene@1"
            base = "icicle.scene:vm10000001"

            [components]
            "game.Stats" = 1

            [[entities]]
            id = "own_prop"
            [entities.components."game.Stats"]
            old_hp = 21.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/base.scene"] = baseToml,
            ["assets/variant.scene"] = variantToml,
        });
        var plugin = new PluginDefinition(
            "game.variant_preserve_v1",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, stats, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var varHandle = app.Assets.Load("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var varInst = app.World.Spawn(
            CoreComponents.SceneId.Init("vinst"),
            SceneComponents.SceneInstance.Init(("scene", varHandle)));
        app.Step(1.0 / 60.0);

        var body = app.World.FindBySceneId("vinst/body")!.Value;
        var ownProp = app.World.FindBySceneId("vinst/own_prop")!.Value;
        Assert.Equal(42f, (float)app.World.Get(ownProp, stats)!["hp"]!);

        // Mutate ONLY the inherited entity `body`, leaving `own_prop` (at schema v1) untouched.
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = body.Raw,
                ["components"] = new JsonObject
                {
                    ["game.Health"] = new JsonObject { ["hp"] = 88.0 },
                },
            }));

        var applied = await SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), varInst, null, null);
        Assert.True(applied.Applied);

        Assert.True(src.TryGetText("assets/variant.scene", out var savedVariantToml));
        var savedDoc = SceneCodec.ParseRaw(savedVariantToml);
        Assert.Equal(1L, savedDoc["components"]!["game.Stats"]!.GetValue<long>());
        var savedOwn = savedDoc["entities"]!.AsArray()
            .OfType<JsonObject>()
            .Single(static e => e["id"]!.GetValue<string>() == "own_prop");
        var savedStats = savedOwn["components"]!["game.Stats"]!.AsObject();
        Assert.True(savedStats.ContainsKey("old_hp"), "Untouched Variant own entity must keep its v1 field intact.");
        Assert.Equal(21.0, savedStats["old_hp"]!.GetValue<double>());

        // Reloading the saved Variant must still migrate old_hp=21 -> hp=42 while applying body.hp=88!
        app.Assets.Reload("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        Assert.Equal(88f, (float)app.World.Get(app.World.FindBySceneId("vinst/body")!.Value, health)!["hp"]!);
        Assert.Equal(42f, (float)app.World.Get(app.World.FindBySceneId("vinst/own_prop")!.Value, stats)!["hp"]!);
    }

    [Fact]
    public async Task SplitOverridesAndResolveBaseDoNotFalseMatchFoldedNestedAddedEntitiesCollidingWithRootId()
    {
        var (reqBase, health, armor, _, _, _, _, _) = MakeTestComponents();

        const string gunToml = """
            id = "fc10000001"
            format = "icicle.scene@1"

            [components]
            "game.Armor" = 1

            [[entities]]
            id = "mount"
            [entities.components."game.Armor"]
            value = 1
            """;

        const string soldierToml = """
            id = "fc10000002"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "sight"
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0

            [[entities]]
            id = "gun"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:fc10000001"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/gun.scene"] = gunToml,
            ["assets/soldier.scene"] = soldierToml,
        });
        var plugin = new PluginDefinition(
            "game.folded_collision",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();

        var soldierHandle = app.Assets.Load("icicle.scene:assets/soldier.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var initialOv = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Health"] = 1, ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["sight"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?> { ["game.Health"] = new JsonObject { ["hp"] = 99.0 } }),
            },
            removedEntities: [],
            addedEntities:
            [
                new SceneAddedEntity("sight", "gun/mount", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 7 } }),
                new SceneAddedEntity("dot", "sight", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 9 } }),
            ]);

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("root"),
            SceneComponents.SceneInstance.Init(("scene", soldierHandle)),
            SceneComponents.SceneOverrides.Init(initialOv));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);

        Assert.Equal(99f, (float)app.World.Get(app.World.FindBySceneId("root/sight")!.Value, health)!["hp"]!);
        Assert.Equal(7, (int)app.World.Get(app.World.FindBySceneId("root/gun/sight")!.Value, armor)!["value"]!);
        Assert.Equal(9, (int)app.World.Get(app.World.FindBySceneId("root/gun/dot")!.Value, armor)!["value"]!);

        // 1. Reverting root entity `sight` must NOT extract unrelated folded `gun/sight` or its child `gun/dot`!
        var revertRootSight = SceneOverrides.Revert(app.World, root, "sight", null, null);
        Assert.True(revertRootSight.Changed);
        Assert.True(!revertRootSight.Overrides.IsEmpty);
        Assert.Equal(50f, (float)app.World.Get(app.World.FindBySceneId("root/sight")!.Value, health)!["hp"]!);
        Assert.NotNull(app.World.FindBySceneId("root/gun/sight"));
        Assert.NotNull(app.World.FindBySceneId("root/gun/dot"));
        Assert.Equal(7, (int)app.World.Get(app.World.FindBySceneId("root/gun/sight")!.Value, armor)!["value"]!);
        Assert.Equal(9, (int)app.World.Get(app.World.FindBySceneId("root/gun/dot")!.Value, armor)!["value"]!);

        // 2. Reverting `gun/sight` extracts BOTH `gun/sight` and its child `gun/dot` cleanly!
        var revertNestedSight = SceneOverrides.Revert(app.World, root, "gun/sight", null, null);
        Assert.True(revertNestedSight.Changed);
        Assert.False(!revertNestedSight.Overrides.IsEmpty);
        Assert.Null(app.World.FindBySceneId("root/gun/sight"));
        Assert.Null(app.World.FindBySceneId("root/gun/dot"));
    }

    [Fact]
    public async Task MergeAndVariantApplyPreserveFollowUpEditsAndRemovalsOnFoldedNestedAddedEntities()
    {
        var (reqBase, health, armor, _, _, _, _, _) = MakeTestComponents();

        const string gunToml = """
            id = "fm10000001"
            format = "icicle.scene@1"

            [components]
            "game.Armor" = 1

            [[entities]]
            id = "mount"
            [entities.components."game.Armor"]
            value = 1
            """;

        const string soldierToml = """
            id = "fm10000002"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "sight"
            [entities.components."game.Health"]
            hp = 50.0
            maxHp = 100.0

            [[entities]]
            id = "gun"
            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:fm10000001"
            """;

        const string variantToml = """
            id = "fm10000003"
            format = "icicle.scene@1"
            base = "icicle.scene:fm10000002"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/gun.scene"] = gunToml,
            ["assets/soldier.scene"] = soldierToml,
            ["assets/variant.scene"] = variantToml,
        });
        var plugin = new PluginDefinition(
            "game.variant_folded_merge",
            requires: [InspectionPlugin.Instance],
            register: [reqBase, health, armor, src]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        // Full Variant apply-to-source lifecycle: add folded entities -> apply -> edit -> apply -> reload -> remove -> apply -> reload.
        var varHandle = app.Assets.Load("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var vinst = app.World.Spawn(
            CoreComponents.SceneId.Init("vinst"),
            SceneComponents.SceneInstance.Init(("scene", varHandle)));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);

        var addOv = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            addedEntities:
            [
                new SceneAddedEntity("sight", "gun/mount", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 4 } }),
                new SceneAddedEntity("cap", "gun", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 2 } }),
            ]);
        SceneOverrides.SetStructural(app.World, vinst, new SceneOverrides.StructuralEdit(Overrides: addOv));
        await SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), vinst, null, null);
        app.Assets.Reload("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);

        var rootSight = app.World.FindBySceneId("vinst/sight")!.Value;
        var gunSight = app.World.FindBySceneId("vinst/gun/sight")!.Value;
        var gunCap = app.World.FindBySceneId("vinst/gun/cap")!.Value;
        Assert.Equal(4, (int)app.World.Get(gunSight, armor)!["value"]!);
        Assert.Equal(2, (int)app.World.Get(gunCap, armor)!["value"]!);

        // Follow-up edit on folded added entities + colliding root entity `sight`, then apply to Variant source!
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = gunSight.Raw,
                ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 15 } },
            },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = gunCap.Raw,
                ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 22 } },
            },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = rootSight.Raw,
                ["components"] = new JsonObject { ["game.Health"] = new JsonObject { ["hp"] = 77.0 } },
            }));
        await SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), vinst, null, null);

        Assert.True(src.TryGetText("assets/variant.scene", out var savedAfterEdit));
        var savedEditOv = SceneOverrideSet.FromJson(SceneCodec.ParseRaw(savedAfterEdit)["overrides"]);
        Assert.False(savedEditOv.Entities.ContainsKey("gun/sight"));
        Assert.False(savedEditOv.Entities.ContainsKey("gun/cap"));
        Assert.True(savedEditOv.Entities.ContainsKey("sight"));

        app.Assets.Reload("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);

        gunSight = app.World.FindBySceneId("vinst/gun/sight")!.Value;
        gunCap = app.World.FindBySceneId("vinst/gun/cap")!.Value;
        rootSight = app.World.FindBySceneId("vinst/sight")!.Value;
        Assert.Equal(15, (int)app.World.Get(gunSight, armor)!["value"]!);
        Assert.Equal(22, (int)app.World.Get(gunCap, armor)!["value"]!);
        Assert.Equal(77f, (float)app.World.Get(rootSight, health)!["hp"]!);

        // Follow-up removal of both folded added entities, then apply to Variant source!
        SceneOverrides.SetStructural(app.World, vinst, new SceneOverrides.StructuralEdit(Overrides: new SceneOverrideSet(removedEntities: ["gun/sight", "gun/cap"])));
        await SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), vinst, null, null);

        Assert.True(src.TryGetText("assets/variant.scene", out var savedAfterRemove));
        var savedRemoveOv = SceneOverrideSet.FromJson(SceneCodec.ParseRaw(savedAfterRemove)["overrides"]);
        Assert.Empty(savedRemoveOv.AddedEntities);
        Assert.Empty(savedRemoveOv.RemovedEntities);
        Assert.True(savedRemoveOv.Entities.ContainsKey("sight"));

        app.Assets.Reload("icicle.scene:assets/variant.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);

        Assert.Null(app.World.FindBySceneId("vinst/gun/sight"));
        Assert.Null(app.World.FindBySceneId("vinst/gun/cap"));
        Assert.Equal(77f, (float)app.World.Get(app.World.FindBySceneId("vinst/sight")!.Value, health)!["hp"]!);
    }

    [Fact]
    public async Task ToCanonicalJsonForHashPrunesUnusedVersionsAfterDroppingEmptySetEntries()
    {
        var (reqBase, health, _, _, _, _, _, _) = MakeTestComponents();
        var plugin = new PluginDefinition("game.hash_prune_versions", register: [reqBase, health]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();

        // Case 1: Only entry is a nested SceneOverrides that canonicalizes to empty `{}` (stray versions only).
        var onlyEmptyNested = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["icicle.SceneOverrides"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["gun"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["icicle.SceneOverrides"] = new JsonObject
                        {
                            ["versions"] = new JsonObject { ["game.Health"] = 1 },
                        },
                    }),
            });

        Assert.Equal("{}", JsonUtil.ToCompactJson(SceneOverrides.ToCanonicalJsonForHash(onlyEmptyNested, app.Assets)));

        // Case 2: Real Health override alongside an empty nested SceneOverrides set entry.
        var mixed = new SceneOverrideSet(
            versions: new Dictionary<string, int>
            {
                ["game.Health"] = 1,
                ["icicle.SceneOverrides"] = 1,
            },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["body"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["game.Health"] = new JsonObject { ["hp"] = 42.0 },
                    }),
                ["gun"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?>
                    {
                        ["icicle.SceneOverrides"] = new JsonObject
                        {
                            ["versions"] = new JsonObject { ["game.Health"] = 1 },
                        },
                    }),
            });

        Assert.Equal(
            """{"versions":{"game.Health":1},"entities":{"body":{"set":{"game.Health":{"hp":42}}}}}""",
            JsonUtil.ToCompactJson(SceneOverrides.ToCanonicalJsonForHash(mixed, app.Assets)));
    }

    /// <summary>
    /// Spawns "root", an instance of a holder whose "gun" is a healthy Scene and whose "door" is a Scene that fails to load,
    /// with <paramref name="overrides"/>, and lets every load settle.
    /// </summary>
    private static async Task<(App App, Entity Root, ComponentDefinition Armor)> SpawnBrokenDoorHolderAsync(SceneOverrideSet overrides)
    {
        var (reqBase, health, armor, _, _, _, _, _) = MakeTestComponents();

        const string gunToml = """
            id = "bk00000001"
            format = "icicle.scene@1"

            [components]
            "game.Armor" = 1

            [[entities]]
            id = "mount"

            [entities.components."game.Armor"]
            value = 1
            """;

        const string holderToml = """
            id = "bk00000002"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "gun"

            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/gun.scene"

            [[entities]]
            id = "door"

            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/broken.scene"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/gun.scene"] = gunToml,
            ["assets/holder.scene"] = holderToml,
            ["assets/broken.scene"] = "this is not a scene",
        });
        var plugin = new PluginDefinition("game.broken_nested", requires: [InspectionPlugin.Instance], register: [reqBase, health, armor, src]);

        var app = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var holder = app.Assets.Load("icicle.scene:assets/holder.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("root"),
            SceneComponents.SceneInstance.Init(("scene", holder)),
            SceneComponents.SceneOverrides.Init(overrides));
        app.Step(1.0 / 60.0);
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Failed, app.Assets.GetState(new AssetHandle(app.Assets.Lookup("icicle.scene:assets/broken.scene")!.Value)));
        return (app, root, armor);
    }

    [Fact]
    public async Task AnOverridePathThroughABrokenNestedSceneIsReportedWhileOtherMembersStayEditable()
    {
        var (app, root, _) = await SpawnBrokenDoorHolderAsync(new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            addedEntities: [new SceneAddedEntity("knob", "door/frame", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 3 } })]));
        await using var _ = app;
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var mount = app.World.FindBySceneId("root/gun/mount")!.Value;

        // A member of the healthy "gun" records its edit; the added Entity under "door" does not get in the way.
        await client.ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = "mutate",
            ["entity"] = mount.Raw,
            ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 9 } },
        }));
        Assert.True(app.World.GetObject<SceneOverrideSet>(root, SceneComponents.SceneOverrides)!.Entities.ContainsKey("gun/mount"));

        // Whether "door/frame" exists cannot be known, so inspecting reports the broken Scene instead of calling it stale.
        SceneOverrides.SetStructural(app.World, root, new SceneOverrides.StructuralEdit(Overrides: new SceneOverrideSet(removedEntities: ["door/frame"])));
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        var error = Assert.Throws<IcicleError>(() => SceneOverrides.Inspect(app.World, root));
        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Contains("broken.scene", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABatchWhoseMemberEditCannotBeRecordedIsUndoneWhole()
    {
        // Finding "lamp" walks past "knob", whose place behind the broken "door" cannot be resolved, so an edit of "lamp"
        // cannot be recorded, and the whole batch is undone.
        var (app, root, armor) = await SpawnBrokenDoorHolderAsync(new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            addedEntities:
            [
                new SceneAddedEntity("knob", "door/frame", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 3 } }),
                new SceneAddedEntity("lamp", "gun/mount", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 4 } }),
            ]));
        await using var _ = app;
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var mount = app.World.FindBySceneId("root/gun/mount")!.Value;
        var lamp = app.World.FindBySceneId("root/gun/lamp")!.Value;

        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = mount.Raw,
                ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 9 } },
            },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = lamp.Raw,
                ["components"] = new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 9 } },
            })));
        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Contains("broken.scene", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, (int)app.World.Get(mount, armor)!["value"]!);
        Assert.Equal(4, (int)app.World.Get(lamp, armor)!["value"]!);
        var ov = app.World.GetObject<SceneOverrideSet>(root, SceneComponents.SceneOverrides)!;
        Assert.Empty(ov.Entities);
        Assert.Equal(["knob", "lamp"], ov.AddedEntities.Select(static a => a.Id));
    }

    [Fact]
    public async Task AnInstanceThatCouldNotSpawnThroughABrokenNestedSceneSpawnsOnceThatSceneIsRepaired()
    {
        var (reqBase, _, armor, _, _, _, _, _) = MakeTestComponents();

        const string gunToml = """
            id = "rp00000001"
            format = "icicle.scene@1"

            [components]
            "game.Armor" = 1

            [[entities]]
            id = "mount"

            [entities.components."game.Armor"]
            value = 1
            """;
        const string armToml = """
            id = "rp00000002"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "gun"

            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/gun.scene"
            """;
        // "rig" adds "sight" under its "gun/mount"; where that lands depends on arm.scene.
        var rigOverrides = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            addedEntities: [new SceneAddedEntity("sight", "gun/mount", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 4 } })]);
        var hostJson = new JsonObject
        {
            ["format"] = "icicle.scene@1",
            ["components"] = new JsonObject { ["icicle.SceneInstance"] = 1, ["icicle.SceneOverrides"] = 1 },
            ["entities"] = new JsonArray(new JsonObject
            {
                ["id"] = "rig",
                ["components"] = new JsonObject
                {
                    ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:assets/arm.scene" },
                    ["icicle.SceneOverrides"] = rigOverrides.ToJson(),
                },
            }),
        };
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/gun.scene"] = gunToml,
            ["assets/arm.scene"] = "this is not a scene",
            ["assets/host.scene"] = hostJson.ToJsonString(),
        });
        var plugin = new PluginDefinition("game.repaired_nested", register: [reqBase, armor, src]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var host = app.Assets.Load("icicle.scene:assets/host.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // The edit of "rig/gun/sight" merges into rig's added Entity, which needs arm.scene, and arm.scene is broken.
        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("root"),
            SceneComponents.SceneInstance.Init(("scene", host)),
            SceneComponents.SceneOverrides.Init(new SceneOverrideSet(
                versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
                entities: new Dictionary<string, SceneEntityOverride>
                {
                    ["rig/gun/sight"] = new(set: new Dictionary<string, JsonNode?> { ["game.Armor"] = new JsonObject { ["value"] = 27 } }),
                })));
        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal(AssetState.Failed, app.Assets.GetState(new AssetHandle(app.Assets.Lookup("icicle.scene:assets/arm.scene")!.Value)));
        Assert.Empty(app.World.Children(root));

        src.SetText("assets/arm.scene", armToml);
        app.Assets.Reload("icicle.scene:assets/arm.scene");
        for (var i = 0; i < 6; i++)
        {
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
        }

        var sight = app.World.FindBySceneId("root/rig/gun/sight");
        Assert.True(sight.HasValue, "root/rig/gun/sight did not spawn after arm.scene was repaired");
        Assert.Equal(27, (int)app.World.Get(sight.Value, armor)!["value"]!);
    }

    [Fact]
    public async Task AnInstanceWhoseOverridesFoldIntoALoadingNestedSceneWaitsThenMergesIntoItsAddedEntity()
    {
        var (reqBase, health, armor, _, _, _, _, _) = MakeTestComponents();

        const string gunToml = """
            id = "ld00000001"
            format = "icicle.scene@1"

            [components]
            "game.Health" = 1

            [[entities]]
            id = "mount"

            [entities.components."game.Health"]
            hp = 10.0
            maxHp = 10.0
            """;

        const string armToml = """
            id = "ld00000002"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneInstance" = 1

            [[entities]]
            id = "gun"

            [entities.components."icicle.SceneInstance"]
            scene = "icicle.scene:assets/gun.scene"
            """;

        // "rig" adds "sight" under its "gun/mount"; whether that lands at "gun/sight" depends on arm.scene.
        var rigOverrides = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            addedEntities: [new SceneAddedEntity("sight", "gun/mount", new JsonObject { ["game.Armor"] = new JsonObject { ["value"] = 4 } })]);
        var hostJson = new JsonObject
        {
            ["format"] = "icicle.scene@1",
            ["components"] = new JsonObject { ["icicle.SceneInstance"] = 1, ["icicle.SceneOverrides"] = 1 },
            ["entities"] = new JsonArray(new JsonObject
            {
                ["id"] = "rig",
                ["components"] = new JsonObject
                {
                    ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:gated/arm.scene" },
                    ["icicle.SceneOverrides"] = rigOverrides.ToJson(),
                },
            }),
        };

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedArm = new GatedSceneSource("gated/", "arm.scene", armToml, gate.Task);
        var mem = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/gun.scene"] = gunToml,
            ["assets/host.scene"] = hostJson.ToJsonString(),
        });
        var plugin = new PluginDefinition("game.nested_loading_merge", register: [reqBase, health, armor, gatedArm, mem]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();

        var host = app.Assets.Load("icicle.scene:assets/host.scene");
        for (var i = 0; i < 2000 && app.Assets.GetState(new AssetHandle(host)) != AssetState.Ready; i++)
        {
            await Task.Delay(1);
            app.Step(0);
        }
        Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(host)));
        Assert.Equal(AssetState.Loading, app.Assets.GetState(new AssetHandle(app.Assets.Lookup("icicle.scene:gated/arm.scene")!.Value)));

        var outerEdit = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Armor"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["rig/gun/sight"] = new SceneEntityOverride(
                    set: new Dictionary<string, JsonNode?> { ["game.Armor"] = new JsonObject { ["value"] = 27 } }),
            });
        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("root"),
            SceneComponents.SceneInstance.Init(("scene", host)),
            SceneComponents.SceneOverrides.Init(outerEdit));
        var hostDoc = SceneCodec.ParseRaw(hostJson.ToJsonString());

        // While arm.scene loads, nothing can say where "sight" lands, so the instance waits rather than guessing.
        Assert.Throws<SceneNotReadyException>(() => SceneOverrides.ApplyToDocument(app.World, hostDoc, outerEdit));
        app.Step(1.0 / 60.0);
        Assert.Empty(app.World.Children(root));
        Assert.Equal("loading", SceneCodec.GetSceneInstanceState(app.World, root)!.State);
        // An edit that has to look a path up inside arm.scene cannot run yet either.
        var waiting = Assert.Throws<IcicleError>(() => SceneOverrides.SetStructural(app.World, root, new SceneOverrides.StructuralEdit(RemoveEntity: "rig/gun")));
        Assert.Equal(IcicleErrorCodes.BadState, waiting.Code);

        gate.TrySetResult();
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);

        var rigOv = app.World.GetObject<SceneOverrideSet>(app.World.FindBySceneId("root/rig")!.Value, SceneComponents.SceneOverrides)!;
        Assert.Empty(rigOv.Entities);
        Assert.Equal(27, Assert.Single(rigOv.AddedEntities).Components["game.Armor"]!["value"]!.GetValue<int>());
        Assert.Equal(27, (int)app.World.Get(app.World.FindBySceneId("root/rig/gun/sight")!.Value, armor)!["value"]!);

        var removedDoc = SceneOverrides.ApplyToDocument(app.World, hostDoc, new SceneOverrideSet(removedEntities: ["rig/gun/sight"]));
        Assert.False(((JsonObject)removedDoc["entities"]![0]!["components"]!).ContainsKey("icicle.SceneOverrides"));
    }

    private sealed class GatedSceneSource(string prefix, string relativePath, string toml, Task gate) : IAssetSource
    {
        public string Id => "game.gated_scene";
        public string Prefix => prefix;

        public async Task<byte[]> ReadAsync(string rel, CancellationToken cancellationToken = default)
        {
            if (!string.Equals(rel, relativePath, StringComparison.Ordinal))
                throw new FileNotFoundException(rel);
            await gate.WaitAsync(cancellationToken);
            return System.Text.Encoding.UTF8.GetBytes(toml);
        }
    }
}
