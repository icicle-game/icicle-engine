using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class WorldStreamingTests
{
    [Fact]
    public async Task LazyAssetRefDoesNotEagerlyLoadCanonicalizesAndPreservesWorldHashInvariance()
    {
        var lazyComp = ComponentDefinition.Define(
            "game.LazyZone",
            ComponentSchema.Create(("scene", FieldSchema.LazyAssetRef("icicle.scene", 256))));

        var field = lazyComp.Schema.GetField("scene").Field;
        Assert.Equal(FieldKind.FixedString, field.Kind);
        Assert.False(field.IsAsset);
        Assert.Null(field.AssetKind);
        Assert.True(field.IsLazyAsset);
        Assert.Equal("icicle.scene", field.LazyAssetKind);
        Assert.Equal(256, field.Size);

        var jsonSchema = field.JsonSchema;
        var meta = jsonSchema["x-icicle"]!.AsObject();
        Assert.Equal("icicle.scene", meta["asset"]!.GetValue<string>());
        Assert.True(meta["lazy"]!.GetValue<bool>());
        Assert.Equal(256, meta["maxBytes"]!.GetValue<int>());
        Assert.Equal(@"^(icicle\.scene:|$)", jsonSchema["pattern"]!.GetValue<string>());
        var typeArr = jsonSchema["type"]!.AsArray().Select(static n => n!.GetValue<string>()).ToArray();
        Assert.Equal(["string", "null"], typeArr);

        var zoneId = "hac6k7xyb3";
        var zoneText = $"""
            id = "{zoneId}"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1

            [[entities]]
            id = "prop"

            [entities.components."icicle.Transform"]
            translation = [1.0, 2.0, 3.0]
            """;

        var mainSceneWithPath = """
            format = "icicle.scene@1"

            [components]
            "game.LazyZone" = 1

            [[entities]]
            id = "holder"

            [entities.components."game.LazyZone"]
            scene = "icicle.scene:Assets/ZoneA.scene"
            """;

        var mainSceneWithId = $"""
            format = "icicle.scene@1"

            [components]
            "game.LazyZone" = 1

            [[entities]]
            id = "holder"

            [entities.components."game.LazyZone"]
            scene = "icicle.scene:{zoneId}"
            """;

        var srcA = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/ZoneA.scene"] = zoneText,
            ["Assets/Main.scene"] = mainSceneWithPath,
        });
        var srcB = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/ZoneA.scene"] = zoneText,
            ["Assets/Main.scene"] = mainSceneWithId,
        });

        var pluginA = new PluginDefinition("game.lazytest", requires: [TransformPlugin.Instance], register: [lazyComp, srcA]);
        var pluginB = new PluginDefinition("game.lazytest", requires: [TransformPlugin.Instance], register: [lazyComp, srcB]);

        await using var appA = App.Create(new AppOptions(Plugins: [pluginA]));
        await using var appB = App.Create(new AppOptions(Plugins: [pluginB]));
        await appA.StartAsync();
        await appB.StartAsync();

        // 1. Loading Main.scene through AssetStore (SceneAssetKind) must NOT eagerly preload ZoneA.scene.
        var mainHandle = appA.Assets.Load("icicle.scene:Assets/Main.scene");
        await appA.Assets.SettledAsync();
        appA.Step(1.0 / 60.0);
        appB.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Ready, appA.Assets.GetState(new AssetHandle(mainHandle)));
        Assert.Null(appA.Assets.Lookup("icicle.scene:Assets/ZoneA.scene"));
        Assert.Null(appA.Assets.Lookup($"icicle.scene:{zoneId}"));
        Assert.Empty(appA.Assets.DependsOn(mainHandle));

        // 2. LoadScene must NOT eagerly load ZoneA.scene, MUST canonicalize path -> AssetId, and must NOT register strong references.
        var spawnedA = SceneCodec.LoadScene(appA.World, SceneCodec.ParseRaw(mainSceneWithPath), SceneLoadMode.Replace);
        Assert.Null(appA.Assets.Lookup($"icicle.scene:{zoneId}"));
        var holderRecA = appA.World.Get(spawnedA[0], lazyComp)!;
        Assert.Equal($"icicle.scene:{zoneId}", holderRecA["scene"]);
        Assert.Empty(AssetReferrers.GetReferences(appA.World));

        _ = SceneCodec.LoadScene(appB.World, SceneCodec.ParseRaw(mainSceneWithId), SceneLoadMode.Replace);
        Assert.Equal(
            WorldHasher.Compute(appA.World, appA.Assets.ResolveCanonicalForHash).Hash,
            WorldHasher.Compute(appB.World, appB.Assets.ResolveCanonicalForHash).Hash);

        // 3. Direct C# world.Insert with raw path vs AssetId must also produce identical WorldHash.
        appA.World.Insert(spawnedA[0], lazyComp.Init(("scene", "icicle.scene:Assets/ZoneA.scene")));
        Assert.Equal(
            WorldHasher.Compute(appA.World, appA.Assets.ResolveCanonicalForHash).Hash,
            WorldHasher.Compute(appB.World, appB.Assets.ResolveCanonicalForHash).Hash);

        // 4. ValueCodec rejects wrong kind prefix and accepts null/empty to clear.
        Assert.Throws<SceneError>(() => ValueCodec.DecodeFields(
            lazyComp.Schema,
            new JsonObject { ["scene"] = "icicle.texture:Assets/Tex.png" },
            "test",
            static (_, _) => Entity.None,
            lazyAssetOf: appA.Assets.CanonicalRef));
        var clearedNull = ValueCodec.DecodeFields(
            lazyComp.Schema,
            new JsonObject { ["scene"] = null },
            "test",
            static (_, _) => Entity.None,
            lazyAssetOf: appA.Assets.CanonicalRef);
        Assert.Equal(string.Empty, clearedNull["scene"]);
        var clearedEmpty = ValueCodec.DecodeFields(
            lazyComp.Schema,
            new JsonObject { ["scene"] = "" },
            "test",
            static (_, _) => Entity.None,
            lazyAssetOf: appA.Assets.CanonicalRef);
        Assert.Equal(string.Empty, clearedEmpty["scene"]);

        // 5. AssetAuthoring.MoveAsync makes a path-based LazyAssetRef in an authored .scene file one by id.
        var srcMove = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/ZoneLoose.scene"] = "format = \"icicle.scene@1\"\nentities = []\n",
            ["Assets/World.scene"] = """
                id = "w1a4hyxtyj"
                format = "icicle.scene@1"

                [components]
                "game.LazyZone" = 1

                [[entities]]
                id = "z"

                [entities.components."game.LazyZone"]
                scene = "icicle.scene:Assets/ZoneLoose.scene"
                """,
        });
        var pluginMove = new PluginDefinition("game.lazytest", requires: [TransformPlugin.Instance], register: [lazyComp, srcMove]);
        await using var appMove = App.Create(new AppOptions(Plugins: [pluginMove]));
        await appMove.StartAsync();
        var move = await AssetAuthoring.MoveAsync(appMove.Assets, "Assets/ZoneLoose.scene", "Assets/Sub/ZoneMoved.scene");
        Assert.Equal(["Assets/World.scene"], move.Rewritten);
        var updatedText = Encoding.UTF8.GetString(await appMove.Assets.ReadFileAsync("Assets/World.scene"));
        Assert.Contains($"icicle.scene:{appMove.Assets.Index.IdOf("Assets/Sub/ZoneMoved.scene")}", updatedText, StringComparison.Ordinal);
    }

    private sealed class CountingRedraw : IRedrawRequest
    {
        public int Count { get; private set; }
        public void Request() => Count++;
    }

    private sealed class GatedAssetSource(string id, string prefix, Dictionary<string, byte[]> files) : IAssetSource
    {
        private readonly Dictionary<string, TaskCompletionSource> _gates = new(StringComparer.Ordinal);
        public List<string> ReadPaths { get; } = [];
        public string Id { get; } = id;
        public string Prefix { get; } = prefix;
        public bool IsBaked => false;
        public bool CanWrite => false;
        public bool CanMove => false;

        public void Gate(string relPath) => _gates[relPath] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release(string relPath)
        {
            if (_gates.TryGetValue(relPath, out var tcs)) tcs.TrySetResult();
        }

        public async Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken = default)
        {
            lock (ReadPaths) ReadPaths.Add(path);
            if (_gates.TryGetValue(path, out var tcs))
                await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (files.TryGetValue(path, out var bytes))
                return (byte[])bytes.Clone();
            throw new NotFoundError($"Missing gated file \"{path}\".");
        }

        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(files.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray());

        public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings) =>
            AssetId.AssetIdsIn(
                files.OrderBy(static kv => kv.Key, StringComparer.Ordinal)
                    .Select(static kv => (kv.Key, Encoding.UTF8.GetString(kv.Value))),
                authoredEndings,
                static x => x);
    }

    private static async Task<JsonNode?> CallRpcAsync(App app, string methodId, JsonObject? parameters = null)
    {
        var entry = app.Registry.GetEntry(InspectionMethodDefinition.Kind, methodId)
            ?? throw new InvalidOperationException($"RPC \"{methodId}\" is not registered.");
        return await entry.Value.InvokeAsync(parameters ?? new JsonObject(), new InspectionContext(app, new InspectionConnection()));
    }

    private static string MakeSimpleZoneScene(string id, int entityCount, string? extraComponent = null, string? extraCompDef = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"id = \"{id}\"");
        sb.AppendLine("format = \"icicle.scene@1\"");
        sb.AppendLine();
        sb.AppendLine("[components]");
        sb.AppendLine("\"icicle.Transform\" = 1");
        if (extraCompDef is not null) sb.AppendLine(extraCompDef);
        for (var i = 0; i < entityCount; i++)
        {
            sb.AppendLine();
            sb.AppendLine("[[entities]]");
            sb.AppendLine($"id = \"e{i}\"");
            sb.AppendLine();
            sb.AppendLine("[entities.components.\"icicle.Transform\"]");
            sb.AppendLine($"translation = [{i + 1}.0, 0.0, 0.0]");
            if (extraComponent is not null && i == 0) sb.AppendLine(extraComponent);
        }
        return sb.ToString();
    }

    [Fact]
    public async Task HysteresisLoadsInRadiusKeepsInDeadbandUnloadsOutsideRecoversMidUnloadAndSupportsCameraFallback()
    {
        var zoneId = "z111111111";
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/ZoneA.scene"] = MakeSimpleZoneScene(zoneId, 6),
        });
        var fakeCamera = ComponentDefinition.Define(
            "icicle.Camera",
            ComponentSchema.Create(
                ("order", FieldSchema.I32),
                ("target", FieldSchema.EnumOf("window", "image"))),
            requires: [CoreComponents.Transform]);
        var camPlugin = new PluginDefinition("icicle.testcam", requires: [TransformPlugin.Instance], register: [fakeCamera]);
        var gamePlugin = new PluginDefinition("game.stream", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, camPlugin, gamePlugin]));
        await app.StartAsync();

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 4u),
            ("maxSpawnEntitiesPerStep", 64u),
            ("maxDespawnEntitiesPerStep", 2u),
            ("editModeStream", false));

        // SubScene centered at (100, 0, 0) with box halfExtents (5, 5, 5): boundary at x=95..105.
        // loadRadius = 10 -> loads at x >= 85; unloadRadius = 20 -> unloads at x < 75.
        var zoneEntity = app.World.Spawn(
            CoreComponents.SceneId.Init("zone_a"),
            CoreComponents.Transform.Init(("translation", new[] { 100f, 0f, 0f })),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", new[] { 5f, 5f, 5f })),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:Assets/ZoneA.scene"),
                ("loadRadius", 10f),
                ("unloadRadius", 20f)));

        // Camera fallback (0 StreamingSource entities): image camera at x=100 is ignored; window camera order 0 at x=0 wins over order 1 at x=100.
        var imgCam = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 100f, 0f, 0f })),
            fakeCamera.Init(("order", -10), ("target", "image")));
        var farWinCam = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            fakeCamera.Init(("order", 0), ("target", "window")));
        _ = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 100f, 0f, 0f })),
            fakeCamera.Init(("order", 1), ("target", "window")));

        app.Step(1.0 / 60.0);
        Assert.Equal("unloaded", app.World.Get(zoneEntity, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Empty(app.World.Children(zoneEntity));
        Assert.Null(app.Assets.Lookup($"icicle.scene:{zoneId}"));

        // Move primary window camera inside loadRadius (x=86 -> SDF distance to box [95..105] is 9m <= 10m).
        app.World.Insert(farWinCam, CoreComponents.Transform.Init(("translation", new[] { 86f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal("loading", app.World.Get(zoneEntity, WorldStreamingComponents.SubSceneState)!["state"]);
        await app.Assets.SettledAsync();

        // Next Step commits asset load & spawns all 6 entities AND places their GlobalTransform immediately (zero origin flicker!).
        app.Step(1.0 / 60.0);
        var stateLoaded = app.World.Get(zoneEntity, WorldStreamingComponents.SubSceneState)!;
        Assert.Equal("loaded", stateLoaded["state"]);
        Assert.Equal(6u, (uint)stateLoaded["spawnedEntities"]!);
        Assert.Equal(6u, (uint)stateLoaded["totalEntities"]!);
        var children = app.World.Children(zoneEntity);
        Assert.Equal(6, children.Count);
        var firstMat = (float[])app.World.Get(children[0], CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.Equal(101f, firstMat[3], 3); // SubScene x=100 + child e0 local x=1 -> 101 on Frame 0!

        // Now add an explicit StreamingSource in the deadband (x=80 -> distance=15m, in (10, 20]): overrides camera fallback, stays loaded!
        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 80f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init(("enabled", true)));
        app.World.Insert(farWinCam, CoreComponents.Transform.Init(("translation", new[] { -500f, 0f, 0f })));
        _ = imgCam;
        app.Step(1.0 / 60.0);
        Assert.Equal("loaded", app.World.Get(zoneEntity, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(6, app.World.Children(zoneEntity).Count);

        // Move StreamingSource outside unloadRadius (x=70 -> distance=25m > 20m): begins budgeted unload (2 entities/Step).
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 70f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        var unloading = app.World.Get(zoneEntity, WorldStreamingComponents.SubSceneState)!;
        Assert.Equal("unloading", unloading["state"]);
        Assert.Equal(4, app.World.Children(zoneEntity).Count);

        // Re-enter <= loadRadius MID-UNLOAD (x=90 -> distance=5m <= 10m): cancels unload cleanly without releasing asset!
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 90f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(app.Assets.Lookup($"icicle.scene:{zoneId}")!.Value)));
        Assert.Equal("loaded", app.World.Get(zoneEntity, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(6, app.World.Children(zoneEntity).Count);

        // Move outside again and let budgeted unload finish across 3 steps (6 / 2 = 3 steps).
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(zoneEntity, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(4, app.World.Children(zoneEntity).Count);
        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(zoneEntity, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(2, app.World.Children(zoneEntity).Count);
        app.Step(1.0 / 60.0);
        Assert.Equal("unloaded", app.World.Get(zoneEntity, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Empty(app.World.Children(zoneEntity));
        // CascadeRelease takes effect on next Step's ApplyLoadsSystem.
        app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo($"icicle.scene:{zoneId}")!.State);
    }

    [Fact]
    public async Task MaxConcurrentLoadsAndPerStepSpawnDespawnBudgetsResolveCrossRefsAndVariants()
    {
        var linkComp = ComponentDefinition.Define(
            "game.Link",
            ComponentSchema.Create(("target", FieldSchema.EntityRef), ("tag", FieldSchema.I32)));

        // Base scene intentionally lists child BEFORE parent and has cross-entity EntityRef from parent -> child and child -> root!
        const string baseScene = """
            id = "b111111111"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "icicle.ChildOf" = 1
            "game.Link" = 1

            [[entities]]
            id = "leaf"

            [entities.components."icicle.Transform"]
            translation = [0.0, 1.0, 0.0]

            [entities.components."icicle.ChildOf"]
            parent = "mid"

            [entities.components."game.Link"]
            target = "root"
            tag = 3

            [[entities]]
            id = "mid"

            [entities.components."icicle.Transform"]
            translation = [0.0, 2.0, 0.0]

            [entities.components."icicle.ChildOf"]
            parent = "root"

            [entities.components."game.Link"]
            target = "leaf"
            tag = 2

            [[entities]]
            id = "root"

            [entities.components."icicle.Transform"]
            translation = [10.0, 0.0, 0.0]

            [entities.components."game.Link"]
            target = "leaf"
            tag = 1
            """;

        // Variant adds 2 more entities (total 5) and overrides root's tag!
        const string variantScene = """
            id = "v111111111"
            format = "icicle.scene@1"
            base = "icicle.scene:b111111111"

            [overrides.versions]
            "game.Link" = 1

            [overrides.entities.root.set."game.Link"]
            tag = 99

            [components]
            "icicle.Transform" = 1
            "icicle.ChildOf" = 1

            [[entities]]
            id = "extraA"

            [entities.components."icicle.Transform"]
            translation = [1.0, 0.0, 0.0]

            [entities.components."icicle.ChildOf"]
            parent = "mid"

            [[entities]]
            id = "extraB"

            [entities.components."icicle.Transform"]
            translation = [2.0, 0.0, 0.0]

            [entities.components."icicle.ChildOf"]
            parent = "leaf"
            """;

        var gated = new GatedAssetSource("game.gated", "Assets/", new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["Base.scene"] = Encoding.UTF8.GetBytes(baseScene),
            ["Variant.scene"] = Encoding.UTF8.GetBytes(variantScene),
            ["Z1.scene"] = Encoding.UTF8.GetBytes(MakeSimpleZoneScene("z211111111", 1)),
            ["Z2.scene"] = Encoding.UTF8.GetBytes(MakeSimpleZoneScene("z222222222", 1)),
            ["Z3.scene"] = Encoding.UTF8.GetBytes(MakeSimpleZoneScene("z233333333", 1)),
            ["Z4.scene"] = Encoding.UTF8.GetBytes(MakeSimpleZoneScene("z244444444", 1)),
        });
        gated.Gate("Z1.scene");
        gated.Gate("Z2.scene");
        gated.Gate("Z3.scene");
        gated.Gate("Z4.scene");

        var plugin = new PluginDefinition("game.budget", register: [linkComp, gated]);
        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 2u),
            ("maxSpawnEntitiesPerStep", 2u),
            ("maxDespawnEntitiesPerStep", 2u),
            ("editModeStream", false));

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        // 4 SubScenes in range with distinct priority / pin so deterministic order is: sPin (pin=true), sHi (prio=10), sNear (dist=5), sFar (dist=15).
        var sFar = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 15f, 0f, 0f })),
            VolumeComponents.Volume.Init(("shape", "sphere"), ("radius", 0f)),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:Assets/Z4.scene"), ("loadRadius", 50f), ("unloadRadius", 60f), ("priority", 0)));
        var sNear = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 5f, 0f, 0f })),
            VolumeComponents.Volume.Init(("shape", "sphere"), ("radius", 0f)),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:Assets/Z3.scene"), ("loadRadius", 50f), ("unloadRadius", 60f), ("priority", 0)));
        var sHi = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 25f, 0f, 0f })),
            VolumeComponents.Volume.Init(("shape", "sphere"), ("radius", 0f)),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:Assets/Z2.scene"), ("loadRadius", 50f), ("unloadRadius", 60f), ("priority", 10)));
        var sPin = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 35f, 0f, 0f })),
            VolumeComponents.Volume.Init(("shape", "sphere"), ("radius", 0f)),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:Assets/Z1.scene"), ("loadRadius", 50f), ("unloadRadius", 60f), ("priority", -5), ("pin", true)));

        // Step 1: only top 2 (sPin, sHi) start loading due to maxConcurrentLoads=2.
        app.Step(1.0 / 60.0);
        Assert.Equal("loading", app.World.Get(sPin, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loading", app.World.Get(sHi, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("unloaded", app.World.Get(sNear, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("unloaded", app.World.Get(sFar, WorldStreamingComponents.SubSceneState)!["state"]);

        gated.Release("Z1.scene");
        gated.Release("Z2.scene");
        await app.Assets.SettledAsync();

        // Step 2: sPin & sHi finish loading & spawn (2 entities total within budget=2); sNear & sFar start loading now!
        app.Step(1.0 / 60.0);
        Assert.Equal("loaded", app.World.Get(sPin, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(sHi, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loading", app.World.Get(sNear, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loading", app.World.Get(sFar, WorldStreamingComponents.SubSceneState)!["state"]);

        gated.Release("Z3.scene");
        gated.Release("Z4.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        Assert.Equal("loaded", app.World.Get(sNear, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(sFar, WorldStreamingComponents.SubSceneState)!["state"]);

        // Now test budgeted Variant spawn (5 entities, budget=2/Step -> 3 Steps!) + topological parent-before-child + cross-entity EntityRefs + leaf-first despawn!
        var variantHolder = app.World.Spawn(
            CoreComponents.SceneId.Init("var_zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", new[] { 2f, 2f, 2f })),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:Assets/Variant.scene"), ("loadRadius", 10f), ("unloadRadius", 15f), ("priority", 50)));

        app.Step(1.0 / 60.0); // unloaded -> loading
        await app.Assets.SettledAsync();
        // Variant preloads base; step to commit both Variant & Base, then begin spawning (2 of 5 entities).
        app.Step(1.0 / 60.0);
        await app.Assets.SettledAsync();
        if ((string)app.World.Get(variantHolder, WorldStreamingComponents.SubSceneState)!["state"]! == "loading")
            app.Step(1.0 / 60.0);

        var st1 = app.World.Get(variantHolder, WorldStreamingComponents.SubSceneState)!;
        Assert.Equal("spawning", st1["state"]);
        Assert.Equal(2u, (uint)st1["spawnedEntities"]!);
        Assert.Equal(5u, (uint)st1["totalEntities"]!);
        // Root and mid must already exist (parent-before-child!), and root must already be parented under variantHolder (NOT a world root).
        var rootEnt = app.World.FindBySceneId("var_zone/root");
        var midEnt = app.World.FindBySceneId("var_zone/mid");
        Assert.True(rootEnt.HasValue && app.World.Alive(rootEnt.Value));
        Assert.True(midEnt.HasValue && app.World.Alive(midEnt.Value));
        Assert.Equal(variantHolder, (Entity)app.World.Get(rootEnt.Value, CoreComponents.ChildOf)!["parent"]!);
        Assert.Equal(rootEnt.Value, (Entity)app.World.Get(midEnt.Value, CoreComponents.ChildOf)!["parent"]!);

        // Step: 4 of 5 spawned.
        app.Step(1.0 / 60.0);
        var st2 = app.World.Get(variantHolder, WorldStreamingComponents.SubSceneState)!;
        Assert.Equal("spawning", st2["state"]);
        Assert.Equal(4u, (uint)st2["spawnedEntities"]!);

        // Step: 5 of 5 spawned -> loaded, and ALL cross-entity EntityRefs + Variant overrides resolved!
        app.Step(1.0 / 60.0);
        var st3 = app.World.Get(variantHolder, WorldStreamingComponents.SubSceneState)!;
        Assert.Equal("loaded", st3["state"]);
        Assert.Equal(5u, (uint)st3["spawnedEntities"]!);
        var leafEnt = app.World.FindBySceneId("var_zone/leaf")!.Value;
        var extraBEnt = app.World.FindBySceneId("var_zone/extraB")!.Value;
        Assert.Equal(leafEnt, (Entity)app.World.Get(rootEnt.Value, linkComp)!["target"]!);
        Assert.Equal(99, (int)app.World.Get(rootEnt.Value, linkComp)!["tag"]!); // Variant override applied!
        Assert.Equal(rootEnt.Value, (Entity)app.World.Get(leafEnt, linkComp)!["target"]!);
        Assert.Equal(leafEnt, (Entity)app.World.Get(extraBEnt, CoreComponents.ChildOf)!["parent"]!);

        // Move source away so variantHolder unloads leaves-first (2/Step): extraB & extraA/leaf MUST despawn before mid & root!
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 200f, 0f, 0f })));
        var despawnOrder = new List<string>();
        app.World.Observe = (kind, e, _comps) =>
        {
            if (kind == StructuralChangeKind.Despawn &&
                app.World.TryLocate(e, out var a, out _, out _) && a.Has(CoreComponents.SceneId))
            {
                var sid = app.World.GetObject<string>(e, CoreComponents.SceneId);
                if (sid is not null && sid.StartsWith("var_zone/", StringComparison.Ordinal))
                    despawnOrder.Add(sid["var_zone/".Length..]);
            }
        };

        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(variantHolder, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.True(app.World.Alive(rootEnt.Value)); // root must still be alive while deeper leaves despawn first!
        Assert.False(app.World.Alive(extraBEnt));    // deepest leaf despawned first!

        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(variantHolder, WorldStreamingComponents.SubSceneState)!["state"]);
        app.Step(1.0 / 60.0);
        Assert.Equal("unloaded", app.World.Get(variantHolder, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(5, despawnOrder.Count);
        Assert.True(despawnOrder.IndexOf("extraB") < despawnOrder.IndexOf("leaf"));
        Assert.True(despawnOrder.IndexOf("leaf") < despawnOrder.IndexOf("mid"));
        Assert.True(despawnOrder.IndexOf("mid") < despawnOrder.IndexOf("root"));
    }

    [Fact]
    public async Task SharedAssetsStayResidentOnUnloadCascadeReleaseFreesUniqueAndCyclesFailClosed()
    {
        var texKind = AssetKindDefinition.DefineSync("game.tex", static (b, _) => Encoding.UTF8.GetString(b), extensions: [".tex"]);
        var propComp = ComponentDefinition.Define("game.Prop", ComponentSchema.Create(("tex", FieldSchema.AssetRef("game.tex"))));

        const string zoneA = """
            id = "za11111111"
            format = "icicle.scene@1"

            [components]
            "game.Prop" = 1

            [[entities]]
            id = "u"
            [entities.components."game.Prop"]
            tex = "game.tex:ta11111111"

            [[entities]]
            id = "s"
            [entities.components."game.Prop"]
            tex = "game.tex:ts11111111"
            """;

        const string zoneB = """
            id = "zb11111111"
            format = "icicle.scene@1"

            [components]
            "game.Prop" = 1

            [[entities]]
            id = "s"
            [entities.components."game.Prop"]
            tex = "game.tex:ts11111111"
            """;

        const string selfNest = """
            id = "zc11111111"
            format = "icicle.scene@1"

            [components]
            "icicle.SubScene" = 1

            [[entities]]
            id = "loop"
            [entities.components."icicle.SubScene"]
            scene = "icicle.scene:zc11111111"
            loadRadius = 100.0
            unloadRadius = 120.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Unique.tex"] = "id = \"ta11111111\"\nunique",
            ["Assets/Shared.tex"] = "id = \"ts11111111\"\nshared",
            ["Assets/ZoneA.scene"] = zoneA,
            ["Assets/ZoneB.scene"] = zoneB,
            ["Assets/SelfNest.scene"] = selfNest,
        });
        var plugin = new PluginDefinition("game.shared", register: [texKind, propComp, src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var entA = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:za11111111"), ("loadRadius", 10f), ("unloadRadius", 15f), ("cascadeRelease", true)));
        var entB = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 50f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:zb11111111"), ("loadRadius", 60f), ("unloadRadius", 80f), ("cascadeRelease", true)));
        var entB2 = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 50f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:zb11111111"), ("loadRadius", 60f), ("unloadRadius", 80f), ("cascadeRelease", true)));

        // Load all 3 SubScenes.
        app.Step(1.0 / 60.0);
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        Assert.Equal("loaded", app.World.Get(entA, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(entB, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(entB2, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("game.tex:ta11111111")!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("game.tex:ts11111111")!.State);

        // Move source to x=50 (outside entA's unloadRadius=15, inside entB & entB2):
        // entA unloads and CascadeReleases ZoneA + Unique.tex, while Shared.tex stays Ready!
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 50f, 0f, 0f })));
        app.Step(1.0 / 60.0); // entA unloads & queues CascadeRelease
        app.Step(1.0 / 60.0); // ApplyLoadsSystem commits release
        Assert.Equal("unloaded", app.World.Get(entA, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:za11111111")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("game.tex:ta11111111")!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("game.tex:ts11111111")!.State);

        // Despawning entB while entB2 STILL uses ZoneB must keep ZoneB and Shared.tex Ready!
        app.World.Despawn(entB);
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("icicle.scene:zb11111111")!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("game.tex:ts11111111")!.State);

        // Despawning entB2 (the last user of ZoneB) cleans up and CascadeReleases ZoneB + Shared.tex!
        app.World.Despawn(entB2);
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:zb11111111")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("game.tex:ts11111111")!.State);

        // Self-nesting cycle fails closed without infinite recursion.
        var cycleRoot = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 50f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:zc11111111"), ("loadRadius", 100f), ("unloadRadius", 120f)));
        app.Step(1.0 / 60.0);
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0); // spawns child "loop"
        app.Step(1.0 / 60.0); // child "loop" detects ancestor cycle -> failed!
        var loopChild = Assert.Single(app.World.Children(cycleRoot));
        Assert.Equal("failed", app.World.Get(loopChild, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Empty(app.World.Children(loopChild));
    }

    [Fact]
    public async Task CascadeReleaseSkipsAMalformedOverrideReferenceHeldByAnotherEntity()
    {
        var texKind = AssetKindDefinition.DefineSync("game.tex", static (b, _) => Encoding.UTF8.GetString(b), extensions: [".tex"]);
        var propComp = ComponentDefinition.Define("game.Prop", ComponentSchema.Create(("tex", FieldSchema.AssetRef("game.tex"))));
        const string zone = """
            id = "zm11111111"
            format = "icicle.scene@1"

            [components]
            "game.Prop" = 1

            [[entities]]
            id = "u"
            [entities.components."game.Prop"]
            tex = "game.tex:tm11111111"
            """;
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Unique.tex"] = "id = \"tm11111111\"\nunique",
            ["Assets/Zone.scene"] = zone,
        });
        var plugin = new PluginDefinition("game.malformed", register: [texKind, propComp, src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());
        var sub = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:zm11111111"), ("loadRadius", 10f), ("unloadRadius", 15f), ("cascadeRelease", true)));
        app.World.Spawn(
            CoreComponents.SceneId.Init("holder"),
            SceneComponents.SceneOverrides.Init(new SceneOverrideSet(
                versions: new Dictionary<string, int> { ["game.Prop"] = 1 },
                entities: new Dictionary<string, SceneEntityOverride>
                {
                    ["ghost"] = new(set: new Dictionary<string, JsonNode?> { ["game.Prop"] = new JsonObject { ["tex"] = "game.tex:../escape" } }),
                })));

        app.Step(1.0 / 60.0);
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        Assert.Equal("loaded", app.World.Get(sub, WorldStreamingComponents.SubSceneState)!["state"]);

        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 50f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal("unloaded", app.World.Get(sub, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:zm11111111")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("game.tex:tm11111111")!.State);
    }

    [Fact]
    public async Task StreamingStatusPinUndoEditModeAndRedrawRequestsWorkDeterministically()
    {
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/ZoneA.scene"] = MakeSimpleZoneScene("ze11111111", 4),
        });
        var plugin = new PluginDefinition("game.edit", register: [src]);

        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, WorldStreamingPlugin.Instance, plugin],
            Mode: AppMode.Edit));
        var redraw = new CountingRedraw();
        app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
        await app.StartAsync();

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 4u),
            ("maxSpawnEntitiesPerStep", 2u),
            ("maxDespawnEntitiesPerStep", 2u),
            ("editModeStream", false));

        _ = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var zone = app.World.Spawn(
            CoreComponents.SceneId.Init("edit_zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:ze11111111"), ("loadRadius", 50f), ("unloadRadius", 65f), ("pin", false)));

        // In EditMode with editModeStream=false, unpinned SubScene stays unloaded even when source is inside!
        app.Step(0.0);
        Assert.Equal("unloaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);

        // Pin via scene.streaming_pin RPC -> mutates pin via ApplyWorldOps and returns reversible inverse + cursor!
        var pinRes = (await CallRpcAsync(app, "scene.streaming_pin", new JsonObject
        {
            ["entity"] = "edit_zone",
            ["pin"] = true,
        }))!.AsObject();
        Assert.True(pinRes["pin"]!.GetValue<bool>());
        Assert.NotNull(pinRes["inverse"]);
        Assert.False(string.IsNullOrEmpty(pinRes["cursor"]!.GetValue<string>()));
        Assert.True((bool)app.World.Get(zone, WorldStreamingComponents.SubScene)!["pin"]!);

        // Now EditMode streams the pinned SubScene across budgeted steps, requesting redraw while spawning!
        app.Step(0.0);
        await app.Assets.SettledAsync();
        var redrawBeforeSpawn = redraw.Count;
        app.Step(0.0); // spawns 2 of 4 -> spawning, requests redraw!
        Assert.Equal("spawning", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.True(redraw.Count > redrawBeforeSpawn);

        var status = (await CallRpcAsync(app, "scene.streaming_status", new JsonObject { ["entity"] = "edit_zone" }))!.AsObject();
        var subArr = status["subScenes"]!.AsArray();
        Assert.Single(subArr);
        Assert.Equal("spawning", subArr[0]!["state"]!.GetValue<string>());
        Assert.Equal(2u, subArr[0]!["spawnedEntities"]!.GetValue<uint>());
        Assert.Equal(4u, subArr[0]!["totalEntities"]!.GetValue<uint>());
        Assert.Equal(1, status["counts"]!["spawning"]!.GetValue<int>());

        app.Step(0.0); // spawns remaining 2 -> loaded
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);

        // Apply inverse op via world.apply to undo pin -> EditMode unloads cleanly!
        _ = await CallRpcAsync(app, "world.apply", new JsonObject { ["ops"] = pinRes["inverse"]!.DeepClone() });
        Assert.False((bool)app.World.Get(zone, WorldStreamingComponents.SubScene)!["pin"]!);
        app.Step(0.0);
        app.Step(0.0);
        Assert.Equal("unloaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
    }

    [Fact]
    public async Task DeterminismAndLayeredContentPackOnDemandStreamingMatchBitExact()
    {
        var zoneAText = MakeSimpleZoneScene("zp11111111", 5);
        var zoneBText = MakeSimpleZoneScene("zp22222222", 5);

        using var ms = new MemoryStream();
        var req = new ContentPackWriteRequest
        {
            BuildTimestamp = 2026_1208_1200_000L,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/ZoneA.scene"] = Encoding.UTF8.GetBytes(zoneAText),
                ["Assets/ZoneB.scene"] = Encoding.UTF8.GetBytes(zoneBText),
            },
            Ids = new Dictionary<string, string>
            {
                ["Assets/ZoneA.scene"] = "zp11111111",
                ["Assets/ZoneB.scene"] = "zp22222222",
            },
        };
        _ = await ContentPack.WriteAsync(ms, req);
        var packBytes = ms.ToArray();

        async Task<(string Hash, string[] ChildIds, bool ZoneBLoadedBeforeMove)> RunOnceAsync()
        {
            var layer = ContentPack.ParseFromMemory(packBytes);
            var packSrc = new LayeredPackAssetSource("game.content", "Assets/", [layer]);
            var plugin = new PluginDefinition("game.packstream", register: [packSrc]);
            await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
            await app.StartAsync();

            app.World.InsertResource(
                WorldStreamingResources.Config,
                ("enabled", true),
                ("maxConcurrentLoads", 2u),
                ("maxSpawnEntitiesPerStep", 2u),
                ("maxDespawnEntitiesPerStep", 2u),
                ("editModeStream", false));

            var source = app.World.Spawn(
                CoreComponents.SceneId.Init("player"),
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                WorldStreamingComponents.StreamingSource.Init());

            var zA = app.World.Spawn(
                CoreComponents.SceneId.Init("zone_a"),
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                VolumeComponents.Volume.Init(),
                WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:zp11111111"), ("loadRadius", 10f), ("unloadRadius", 20f)));
            var zB = app.World.Spawn(
                CoreComponents.SceneId.Init("zone_b"),
                CoreComponents.Transform.Init(("translation", new[] { 200f, 0f, 0f })),
                VolumeComponents.Volume.Init(),
                WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:zp22222222"), ("loadRadius", 10f), ("unloadRadius", 20f)));

            for (var i = 0; i < 6; i++)
            {
                app.Step(1.0 / 60.0);
                await app.Assets.SettledAsync();
            }

            // ZoneA loaded on demand from .icpak, ZoneB was NEVER loaded yet!
            Assert.Equal("loaded", app.World.Get(zA, WorldStreamingComponents.SubSceneState)!["state"]);
            Assert.Equal("unloaded", app.World.Get(zB, WorldStreamingComponents.SubSceneState)!["state"]);
            var zoneBLoadedBeforeMove = app.Assets.Lookup("icicle.scene:zp22222222") is not null;

            // Move to ZoneB -> ZoneA unloads and ZoneB streams in on demand from .icpak!
            app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 200f, 0f, 0f })));
            for (var i = 0; i < 6; i++)
            {
                app.Step(1.0 / 60.0);
                await app.Assets.SettledAsync();
            }

            Assert.Equal("unloaded", app.World.Get(zA, WorldStreamingComponents.SubSceneState)!["state"]);
            Assert.Equal("loaded", app.World.Get(zB, WorldStreamingComponents.SubSceneState)!["state"]);

            var childIds = app.World.Children(zB)
                .Select(e => app.World.GetObject<string>(e, CoreComponents.SceneId) ?? string.Empty)
                .ToArray();
            var hash = WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash;
            return (hash, childIds, zoneBLoadedBeforeMove);
        }

        var run1 = await RunOnceAsync();
        var run2 = await RunOnceAsync();

        Assert.False(run1.ZoneBLoadedBeforeMove);
        Assert.Equal(run1.Hash, run2.Hash);
        Assert.Equal(run1.ChildIds, run2.ChildIds);
        Assert.Equal(["zone_b/e0", "zone_b/e1", "zone_b/e2", "zone_b/e3", "zone_b/e4"], run1.ChildIds);
    }

    [Fact]
    public async Task SharedVariantBaseStaysResidentOnCascadeReleaseAndActiveSubScenesAreNotUnreferenced()
    {
        var texKind = AssetKindDefinition.DefineSync("game.tex", static (b, _) => Encoding.UTF8.GetString(b), extensions: [".tex"]);
        var propComp = ComponentDefinition.Define("game.Prop", ComponentSchema.Create(("tex", FieldSchema.AssetRef("game.tex"))));

        const string pavilionBase = """
            id = "pb11111111"
            format = "icicle.scene@1"

            [components]
            "game.Prop" = 1

            [[entities]]
            id = "pillar"
            [entities.components."game.Prop"]
            tex = "game.tex:tb11111111"
            """;

        const string pavilionGold = """
            id = "pg11111111"
            format = "icicle.scene@1"
            base = "icicle.scene:pb11111111"

            [overrides.versions]
            "game.Prop" = 1

            [overrides.entities.pillar.set."game.Prop"]
            tex = "game.tex:tg11111111"
            """;

        const string pavilionSilver = """
            id = "ps11111111"
            format = "icicle.scene@1"
            base = "icicle.scene:pb11111111"

            [overrides.versions]
            "game.Prop" = 1

            [overrides.entities.pillar.set."game.Prop"]
            tex = "game.tex:ts22222222"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Base.tex"] = "id = \"tb11111111\"\nbase",
            ["Assets/Gold.tex"] = "id = \"tg11111111\"\ngold",
            ["Assets/Silver.tex"] = "id = \"ts22222222\"\nsilver",
            ["Assets/PavilionBase.scene"] = pavilionBase,
            ["Assets/PavilionGold.scene"] = pavilionGold,
            ["Assets/PavilionSilver.scene"] = pavilionSilver,
        });
        var plugin = new PluginDefinition("game.variantstream", register: [texKind, propComp, src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var subGold = app.World.Spawn(
            CoreComponents.SceneId.Init("sub_gold"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:pg11111111"), ("loadRadius", 10f), ("unloadRadius", 15f), ("cascadeRelease", true)));

        var subBase = app.World.Spawn(
            CoreComponents.SceneId.Init("sub_base"),
            CoreComponents.Transform.Init(("translation", new[] { 50f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:pb11111111"), ("loadRadius", 60f), ("unloadRadius", 80f), ("cascadeRelease", true)));

        var subSilver = app.World.Spawn(
            CoreComponents.SceneId.Init("sub_silver"),
            CoreComponents.Transform.Init(("translation", new[] { 200f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:ps11111111"), ("loadRadius", 10f), ("unloadRadius", 15f), ("cascadeRelease", true)));

        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(subGold, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(subBase, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("unloaded", app.World.Get(subSilver, WorldStreamingComponents.SubSceneState)!["state"]);

        // Active streamed scenes must NOT be reported as unreferenced.
        var unref = AssetReferrers.GetUnreferenced(app.World);
        Assert.DoesNotContain("icicle.scene:pg11111111", unref);
        Assert.DoesNotContain("icicle.scene:pb11111111", unref);

        // Move source to x=50 so subGold unloads with cascadeRelease=true while subBase stays loaded.
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 50f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal("unloaded", app.World.Get(subGold, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(subBase, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:pg11111111")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("game.tex:tg11111111")!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("icicle.scene:pb11111111")!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("game.tex:tb11111111")!.State);

        // Move source to x=200 so subSilver loads (sharing PavilionBase) and subBase unloads.
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 200f, 0f, 0f })));
        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("unloaded", app.World.Get(subBase, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(subSilver, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("icicle.scene:ps11111111")!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("icicle.scene:pb11111111")!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("game.tex:ts22222222")!.State);
        Assert.DoesNotContain("icicle.scene:ps11111111", AssetReferrers.GetUnreferenced(app.World));
        Assert.DoesNotContain("icicle.scene:pb11111111", AssetReferrers.GetUnreferenced(app.World));

        // Move far away so subSilver unloads too -> all remaining assets release cleanly.
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 1000f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal("unloaded", app.World.Get(subSilver, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:ps11111111")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:pb11111111")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("game.tex:ts22222222")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("game.tex:tb11111111")!.State);
    }

    [Fact]
    public async Task SubSceneReferencingAncestorVariantBaseFailsClosedImmediately()
    {
        const string baseScene = """
            id = "cs50000001"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1

            [[entities]]
            id = "marker"
            [entities.components."icicle.Transform"]
            translation = [1.0, 0.0, 0.0]
            """;

        const string variantWithSubSceneBase = """
            id = "cs50000002"
            format = "icicle.scene@1"
            base = "icicle.scene:cs50000001"

            [components]
            "icicle.Volume" = 1
            "icicle.SubScene" = 1

            [[entities]]
            id = "inner_sub"
            [entities.components."icicle.Volume"]
            shape = "box"
            [entities.components."icicle.SubScene"]
            scene = "icicle.scene:cs50000001"
            loadRadius = 100.0
            unloadRadius = 120.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Base.scene"] = baseScene,
            ["Assets/Var.scene"] = variantWithSubSceneBase,
        });
        var plugin = new PluginDefinition("game.subscene_var_cycle", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        _ = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var varHandle = app.Assets.Load("icicle.scene:cs50000002");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var instV = app.World.Spawn(
            CoreComponents.SceneId.Init("inst_v"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            SceneComponents.SceneInstance.Init(("scene", varHandle)));

        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }

        var innerSub = app.World.FindBySceneId("inst_v/inner_sub")!.Value;
        Assert.Equal("failed", app.World.Get(innerSub, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Empty(app.World.Children(innerSub));
    }

    [Fact]
    public async Task SubSceneAndDerivedChildrenRejectSceneOverridesEditsAndInstanceRpcs()
    {
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Zone.scene"] = MakeSimpleZoneScene("zs60000001", 2),
        });
        var plugin = new PluginDefinition("game.subscene_guard", register: [src]);

        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, WorldStreamingPlugin.Instance, plugin],
            Mode: AppMode.Play));
        await app.StartAsync();

        _ = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var zone = app.World.Spawn(
            CoreComponents.SceneId.Init("zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:zs60000001"), ("loadRadius", 50f), ("unloadRadius", 65f)));

        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        var child = app.World.FindBySceneId("zone/e0")!.Value;
        var origPos = ((float[])app.World.Get(child, CoreComponents.Transform)!["translation"]!).ToArray();

        // 1. world.apply on a SubScene derived child must fail with Forbidden and never write ghost SceneOverrides.
        var applyErr = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, "world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(
                new JsonObject
                {
                    ["op"] = "mutate",
                    ["entity"] = child.Raw,
                    ["components"] = new JsonObject
                    {
                        ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(99.0, 0.0, 0.0) },
                    },
                }),
        }));
        Assert.Equal(IcicleErrorCodes.Forbidden, applyErr.Code);
        Assert.Equal(origPos, (float[])app.World.Get(child, CoreComponents.Transform)!["translation"]!);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(zone, SceneComponents.SceneOverrides));

        // 2. ComponentSnippet.Paste onto a SubScene derived child must fail with the same Forbidden error.
        const string snippet = """
            format = "icicle.components@1"

            [versions]
            "icicle.Transform" = 1

            [components."icicle.Transform"]
            translation = [42.0, 0.0, 0.0]
            """;
        var pasteErr = Assert.Throws<IcicleError>(() => ComponentSnippet.Paste(app.World, [child], snippet));
        Assert.Equal(IcicleErrorCodes.Forbidden, pasteErr.Code);
        Assert.Equal(applyErr.Message, pasteErr.Message);
        Assert.Equal(origPos, (float[])app.World.Get(child, CoreComponents.Transform)!["translation"]!);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(zone, SceneComponents.SceneOverrides));

        // 3. scene.instance_* RPCs must reject both the SubScene root and its derived children with Forbidden.
        foreach (var target in new[] { zone.Raw, child.Raw })
        {
            var ovErr = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, "scene.instance_overrides", new JsonObject { ["entity"] = target }));
            Assert.Equal(IcicleErrorCodes.Forbidden, ovErr.Code);

            var setErr = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, "scene.instance_set_override", new JsonObject
            {
                ["entity"] = target,
                ["removeEntity"] = "e0",
            }));
            Assert.Equal(IcicleErrorCodes.Forbidden, setErr.Code);

            var revErr = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, "scene.instance_revert_override", new JsonObject { ["entity"] = target }));
            Assert.Equal(IcicleErrorCodes.Forbidden, revErr.Code);

            var srcErr = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, "scene.instance_apply_to_source", new JsonObject { ["entity"] = target }));
            Assert.Equal(IcicleErrorCodes.Forbidden, srcErr.Code);
        }
        Assert.Null(app.World.GetObject<SceneOverrideSet>(zone, SceneComponents.SceneOverrides));

        // A Sub-Scene member is refused by the same gate as world.apply.
        var memberErr = Assert.Throws<IcicleError>(() => SceneOverrides.Inspect(app.World, child));
        Assert.Equal(applyErr.Message, memberErr.Message);
    }

    [Fact]
    public async Task AlreadyReadySceneRequestsRedrawOnDemandAndStagedSpawnUpdatesNestedTransforms()
    {
        const string cachedScene = """
            id = "zr70000001"
            format = "icicle.scene@1"

            [components]
            "icicle.ChildOf" = 1
            "icicle.Transform" = 1

            [[entities]]
            id = "root_a"
            [entities.components."icicle.Transform"]
            translation = [10.0, 0.0, 0.0]

            [[entities]]
            id = "root_b"
            [entities.components."icicle.Transform"]
            translation = [20.0, 0.0, 0.0]

            [[entities]]
            id = "leaf_a"
            [entities.components."icicle.ChildOf"]
            parent = "root_a"
            [entities.components."icicle.Transform"]
            translation = [0.0, 5.0, 0.0]

            [[entities]]
            id = "leaf_b"
            [entities.components."icicle.ChildOf"]
            parent = "root_b"
            [entities.components."icicle.Transform"]
            translation = [0.0, 7.0, 0.0]
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Cached.scene"] = cachedScene,
        });
        var plugin = new PluginDefinition("game.cached_redraw", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        var redraw = new CountingRedraw();
        app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
        await app.StartAsync();

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 4u),
            ("maxSpawnEntitiesPerStep", 2u),
            ("maxDespawnEntitiesPerStep", 64u),
            ("editModeStream", false));

        // Preload Assets/Cached.scene so it is ALREADY Ready before SubScene requests it.
        var cachedHandle = app.Assets.Load("icicle.scene:zr70000001");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(cachedHandle)));

        _ = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 100f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var zone = app.World.Spawn(
            CoreComponents.SceneId.Init("zone"),
            CoreComponents.Transform.Init(("translation", new[] { 100f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:zr70000001"), ("loadRadius", 50f), ("unloadRadius", 65f)));

        var redrawBefore = redraw.Count;
        app.Step(1.0 / 60.0); // Phase 6 enters "loading" with an already-Ready asset!
        Assert.Equal("loading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.True(redraw.Count > redrawBefore, "Already-Ready SubScene in loading state must request redraw for on-demand steppers.");

        // Step 2: spawns root_a and root_b; their GlobalTransforms must immediately reflect zone's (100,0,0) offset.
        app.Step(1.0 / 60.0);
        Assert.Equal("spawning", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        var rootA = app.World.FindBySceneId("zone/root_a")!.Value;
        var rootAMat = (float[])app.World.Get(rootA, CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.Equal(110f, rootAMat[3], 3);
        Assert.Equal(0f, rootAMat[7], 3);

        // Step 3: spawns leaf_a and leaf_b; their GlobalTransforms must immediately inherit root_a/root_b global transforms!
        app.Step(1.0 / 60.0);
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        var leafA = app.World.FindBySceneId("zone/leaf_a")!.Value;
        var leafB = app.World.FindBySceneId("zone/leaf_b")!.Value;
        var leafAMat = (float[])app.World.Get(leafA, CoreComponents.GlobalTransform)!["matrix"]!;
        var leafBMat = (float[])app.World.Get(leafB, CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.Equal(110f, leafAMat[3], 3);
        Assert.Equal(5f, leafAMat[7], 3);
        Assert.Equal(120f, leafBMat[3], 3);
        Assert.Equal(7f, leafBMat[7], 3);
    }

    [Fact]
    public async Task ExternalSubSceneDespawnCleansUpSceneInstanceLedgerEntries()
    {
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Zone.scene"] = MakeSimpleZoneScene("zd70000001", 4),
        });
        var plugin = new PluginDefinition("game.despawn_ledger", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        _ = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var zone = app.World.Spawn(
            CoreComponents.SceneId.Init("zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:zd70000001"), ("loadRadius", 50f), ("unloadRadius", 65f)));

        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        var ledger = SceneInstanceLedger.For(app.World);
        Assert.Equal(4, ledger.Count);

        // External world.Despawn(zone) followed by Step must remove all dead derived entries from SceneInstanceLedger!
        app.World.Despawn(zone);
        app.Step(1.0 / 60.0);
        Assert.Equal(0, ledger.Count);
    }

    [Fact]
    public async Task ConcurrentVariantSubSceneUnloadDoesNotBreakPendingSiblingVariantAndReleasedBaseReloads()
    {
        const string baseToml = """
            id = "vb00000001"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1

            [[entities]]
            id = "pillar"

            [entities.components."icicle.Transform"]
            translation = [0.0, 1.0, 0.0]
            """;

        const string var1Toml = """
            id = "vb00000002"
            format = "icicle.scene@1"
            base = "icicle.scene:vb00000001"

            [overrides.versions]
            "icicle.Transform" = 1

            [overrides.entities.pillar.set."icicle.Transform"]
            translation = [1.0, 1.0, 0.0]
            """;

        const string var2Toml = """
            id = "vb00000003"
            format = "icicle.scene@1"
            base = "icicle.scene:vb00000001"

            [overrides.versions]
            "icicle.Transform" = 1

            [overrides.entities.pillar.set."icicle.Transform"]
            translation = [2.0, 1.0, 0.0]
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Base.scene"] = baseToml,
            ["Assets/Var1.scene"] = var1Toml,
            ["Assets/Var2.scene"] = var2Toml,
        });
        var plugin = new PluginDefinition("game.variant_race", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var subA = app.World.Spawn(
            CoreComponents.SceneId.Init("sub_a"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:vb00000002"),
                ("loadRadius", 20f),
                ("unloadRadius", 30f),
                ("cascadeRelease", true)));

        var subB = app.World.Spawn(
            CoreComponents.SceneId.Init("sub_b"),
            CoreComponents.Transform.Init(("translation", new[] { 200f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:vb00000003"),
                ("loadRadius", 20f),
                ("unloadRadius", 30f),
                ("cascadeRelease", true)));

        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(subA, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("unloaded", app.World.Get(subB, WorldStreamingComponents.SubSceneState)!["state"]);

        // Part A: Var2 finishes decoding into _commitQueue BEFORE ApplyPending runs while SubA unloads & runs CascadeRelease.
        var baseHandle = app.Assets.Lookup("icicle.scene:vb00000001")!.Value;
        var var2Handle = app.Assets.Load("icicle.scene:vb00000003");
        await app.Assets.SettledAsync();
        Assert.Contains(baseHandle, app.Assets.DependsOn(var2Handle));

        // Unload SubA and move source to SubB; CascadeRelease on Var1 must NOT release Base while Var2's queued commit depends on Base.
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 200f, 0f, 0f })));
        var cascadeReleased = AssetReferrers.CascadeRelease(app.World, "icicle.scene:vb00000002");
        Assert.DoesNotContain("icicle.scene:vb00000001", cascadeReleased);

        for (var i = 0; i < 5; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("unloaded", app.World.Get(subA, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(subB, WorldStreamingComponents.SubSceneState)!["state"]);

        // Part B: Even if Base IS explicitly Released while Var2 is Ready, SubScene / ResolveSceneDocument reloads Base instead of failing!
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 500f, 0f, 0f })));
        for (var i = 0; i < 3; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("unloaded", app.World.Get(subB, WorldStreamingComponents.SubSceneState)!["state"]);

        // Load Var2, commit, then explicitly release only Base so Var2 is Ready while Base is Released.
        _ = app.Assets.Load("icicle.scene:vb00000003");
        await app.Assets.SettledAsync();
        app.Assets.ApplyPending();
        app.Assets.Release("icicle.scene:vb00000001");
        app.Assets.ApplyPending();
        Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(var2Handle)));
        Assert.Equal(AssetState.Released, app.Assets.GetState(new AssetHandle(baseHandle)));

        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 200f, 0f, 0f })));
        for (var i = 0; i < 5; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(subB, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(AssetState.Ready, app.Assets.GetState(new AssetHandle(baseHandle)));
    }

    [Fact]
    public async Task NestedSubSceneStreamsInTheStepItsSceneInstanceSpawnsButAStagedSpawnAsksForTheNextStep()
    {
        const string holderToml = """
            id = "rd10000002"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "icicle.Volume" = 1
            "icicle.SubScene" = 1

            [[entities]]
            id = "zone"

            [entities.components."icicle.Transform"]
            translation = [0.0, 0.0, 0.0]

            [entities.components."icicle.Volume"]

            [entities.components."icicle.SubScene"]
            scene = "icicle.scene:rd10000001"
            loadRadius = 100.0
            unloadRadius = 120.0
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Zone.scene"] = MakeSimpleZoneScene("rd10000001", 2),
            ["Assets/Holder.scene"] = holderToml,
        });
        var plugin = new PluginDefinition("game.nested_redraw", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        var redraw = new CountingRedraw();
        app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
        await app.StartAsync();

        _ = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());
        var holder = app.Assets.Load("icicle.scene:rd10000002");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        // A Scene Instance spawns in First, so World Streaming sees its nested Sub-Scene in the same Step.
        _ = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            CoreComponents.Transform.Init(),
            SceneComponents.SceneInstance.Init(("scene", holder)));
        app.Step(1.0 / 60.0);
        var instZone = app.World.FindBySceneId("inst/zone")!.Value;
        Assert.Equal("loading", app.World.Get(instZone, WorldStreamingComponents.SubSceneState)!["state"]);
        for (var i = 0; i < 4; i++)
        {
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
        }
        Assert.Equal("loaded", app.World.Get(instZone, WorldStreamingComponents.SubSceneState)!["state"]);

        // World Streaming collects this Step's Sub-Scenes before its staged spawn, so a nested one waits a Step.
        var sub = app.World.Spawn(
            CoreComponents.SceneId.Init("sub"),
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:rd10000002"), ("loadRadius", 50f), ("unloadRadius", 65f)));
        app.Step(1.0 / 60.0);
        Assert.Equal("loading", app.World.Get(sub, WorldStreamingComponents.SubSceneState)!["state"]);

        var redrawBefore = redraw.Count;
        app.Step(1.0 / 60.0);
        Assert.Equal("loaded", app.World.Get(sub, WorldStreamingComponents.SubSceneState)!["state"]);
        var subZone = app.World.FindBySceneId("sub/zone")!.Value;
        Assert.Null(app.World.Get(subZone, WorldStreamingComponents.SubSceneState));
        Assert.True(redraw.Count > redrawBefore, "A staged spawn that makes a nested Sub-Scene must ask on-demand Apps for the Step that streams it.");

        app.Step(1.0 / 60.0);
        Assert.NotNull(app.World.Get(subZone, WorldStreamingComponents.SubSceneState));
    }

    [Fact]
    public async Task BudgetedUnloadOfOuterSubSceneContainingActiveOrSpawningInnerSubSceneSucceedsWithoutCrashOrLeak()
    {
        var innerToml = MakeSimpleZoneScene("nx10000001", 4);
        const string outerToml = """
            id = "nx10000002"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "icicle.Volume" = 1
            "icicle.SubScene" = 1

            [[entities]]
            id = "outer_prop"

            [entities.components."icicle.Transform"]
            translation = [0.0, 0.0, 0.0]

            [[entities]]
            id = "inner_sub"

            [entities.components."icicle.Transform"]
            translation = [0.0, 0.0, 0.0]

            [entities.components."icicle.Volume"]

            [entities.components."icicle.SubScene"]
            scene = "icicle.scene:nx10000001"
            loadRadius = 100.0
            unloadRadius = 120.0
            pin = true
            cascadeRelease = true
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Inner.scene"] = innerToml,
            ["Assets/Outer.scene"] = outerToml,
        });
        var plugin = new PluginDefinition("game.nested_unload", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 4u),
            ("maxSpawnEntitiesPerStep", 64u),
            ("maxDespawnEntitiesPerStep", 2u),
            ("editModeStream", false));

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var outer = app.World.Spawn(
            CoreComponents.SceneId.Init("outer"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:nx10000002"),
                ("loadRadius", 20f),
                ("unloadRadius", 30f),
                ("cascadeRelease", true)));

        for (var i = 0; i < 8; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        var innerEnt = app.World.FindBySceneId("outer/inner_sub")!.Value;
        Assert.Equal("loaded", app.World.Get(outer, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(innerEnt, WorldStreamingComponents.SubSceneState)!["state"]);

        // Case A: Move source far away so Outer unloads across multiple Steps while Inner has pin=true.
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 500f, 0f, 0f })));
        for (var i = 0; i < 10; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("unloaded", app.World.Get(outer, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Empty(app.World.Children(outer));
        Assert.Equal(0, SceneInstanceLedger.For(app.World).Count);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:nx10000002")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:nx10000001")!.State);

        // Case B: Reload Outer with maxSpawnEntitiesPerStep=1 so Inner enters "spawning" mid-job, then unload Outer immediately!
        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 4u),
            ("maxSpawnEntitiesPerStep", 1u),
            ("maxDespawnEntitiesPerStep", 2u),
            ("editModeStream", false));
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));

        Entity? spawningInner = null;
        for (var i = 0; i < 15; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
            var maybeInner = app.World.FindBySceneId("outer/inner_sub");
            if (maybeInner.HasValue && (string?)app.World.Get(maybeInner.Value, WorldStreamingComponents.SubSceneState)?["state"] == "spawning")
            {
                spawningInner = maybeInner.Value;
                break;
            }
        }
        Assert.True(spawningInner.HasValue, "Expected Inner SubScene to reach spawning state.");

        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 500f, 0f, 0f })));
        for (var i = 0; i < 10; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("unloaded", app.World.Get(outer, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Empty(app.World.Children(outer));
        Assert.Equal(0, SceneInstanceLedger.For(app.World).Count);
    }

    [Fact]
    public async Task SubSceneRecoversWhenMalformedSceneRefFixedWhileStillInLoadRadius()
    {
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Zone.scene"] = MakeSimpleZoneScene("rz10000001", 2),
        });
        var plugin = new PluginDefinition("game.malformed_recover", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        _ = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var zone = app.World.Spawn(
            CoreComponents.SceneId.Init("zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "malformed_without_colon"),
                ("loadRadius", 50f),
                ("unloadRadius", 65f)));

        app.Step(1.0 / 60.0);
        Assert.Equal("failed", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(0u, (uint)app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["sceneHandle"]!);

        // Fix SubScene.scene while source stays inside loadRadius -> must recover without leaving range!
        app.World.Insert(zone, WorldStreamingComponents.SubScene.Init(
            ("scene", "icicle.scene:rz10000001"),
            ("loadRadius", 50f),
            ("unloadRadius", 65f)));

        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(2, app.World.Children(zone).Count);
    }

    [Fact]
    public async Task HotReloadInHysteresisBandReloadsAndMultiStepHotReloadRespectsDespawnBudget()
    {
        static string MakeMultiEntityScene(string id, float xOffset)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"id = \"{id}\"");
            sb.AppendLine("format = \"icicle.scene@1\"");
            sb.AppendLine();
            sb.AppendLine("[components]");
            sb.AppendLine("\"icicle.Transform\" = 1");
            for (var i = 0; i < 6; i++)
            {
                sb.AppendLine();
                sb.AppendLine("[[entities]]");
                sb.AppendLine($"id = \"node_{i}\"");
                sb.AppendLine("[entities.components.\"icicle.Transform\"]");
                sb.AppendLine($"translation = [{(xOffset + i):0.0}, 0.0, 0.0]");
            }
            return sb.ToString();
        }

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Zone.scene"] = MakeMultiEntityScene("hr20000001", 10f),
        });
        var plugin = new PluginDefinition("game.stream_hr_budget", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 4u),
            ("maxSpawnEntitiesPerStep", 64u),
            ("maxDespawnEntitiesPerStep", 2u),
            ("editModeStream", false));

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var zone = app.World.Spawn(
            CoreComponents.SceneId.Init("zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:hr20000001"),
                ("loadRadius", 20f),
                ("unloadRadius", 40f),
                ("cascadeRelease", true)));

        for (var i = 0; i < 5; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(6, app.World.Children(zone).Count);
        Assert.Equal(10f, ((float[])app.World.Get(app.World.FindBySceneId("zone/node_0")!.Value, CoreComponents.Transform)!["translation"]!)[0]);

        // 1. Hot-reload in the hysteresis band (loadRadius < 30 <= unloadRadius): must NOT permanently unload!
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 30f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);

        await app.Assets.WriteFileAsync("Assets/Zone.scene", Encoding.UTF8.GetBytes(MakeMultiEntityScene("hr20000001", 25f)));
        app.Assets.Reload("icicle.scene:hr20000001");
        await app.Assets.SettledAsync();

        for (var i = 0; i < 8; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(6, app.World.Children(zone).Count);
        Assert.Equal(25f, ((float[])app.World.Get(app.World.FindBySceneId("zone/node_0")!.Value, CoreComponents.Transform)!["translation"]!)[0]);

        // 2. Multi-step hot-reload while WantsLoad == true must honor maxDespawnEntitiesPerStep=2 across every step!
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        await app.Assets.WriteFileAsync("Assets/Zone.scene", Encoding.UTF8.GetBytes(MakeMultiEntityScene("hr20000001", 40f)));
        app.Assets.Reload("icicle.scene:hr20000001");
        await app.Assets.SettledAsync();

        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(4, app.World.Children(zone).Count);

        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(2, app.World.Children(zone).Count);

        app.Step(1.0 / 60.0);
        Assert.Equal("loading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Empty(app.World.Children(zone));

        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(40f, ((float[])app.World.Get(app.World.FindBySceneId("zone/node_0")!.Value, CoreComponents.Transform)!["translation"]!)[0]);

        // 3. Leaving unloadRadius mid-hot-reload cancels pending reload and cascade-releases the scene cleanly!
        await app.Assets.WriteFileAsync("Assets/Zone.scene", Encoding.UTF8.GetBytes(MakeMultiEntityScene("hr20000001", 55f)));
        app.Assets.Reload("icicle.scene:hr20000001");
        await app.Assets.SettledAsync();

        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(4, app.World.Children(zone).Count);

        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 500f, 0f, 0f })));
        for (var i = 0; i < 6; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("unloaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Empty(app.World.Children(zone));
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:hr20000001")!.State);
    }

    [Fact]
    public async Task GlobalTransformOnlyEntitiesWorkForFallbackCameraAndMatchVolumeMathMatrixOf()
    {
        static float[] TranslateMatrix(float x, float y, float z) =>
            [1f, 0f, 0f, x, 0f, 1f, 0f, y, 0f, 0f, 1f, z];

        const string zoneToml = """
            id = "gt10000001"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1

            [[entities]]
            id = "marker"
            [entities.components."icicle.Transform"]
            translation = [3.0, 0.0, 0.0]
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Zone.scene"] = zoneToml,
        });
        var fakeCamera = ComponentDefinition.Define(
            "icicle.Camera",
            ComponentSchema.Create(
                ("order", FieldSchema.I32),
                ("target", FieldSchema.EnumOf("window", "image"))));
        var camPlugin = new PluginDefinition("icicle.testcam_gt", register: [fakeCamera]);
        var plugin = new PluginDefinition("game.gt_only", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, camPlugin, plugin]));
        await app.StartAsync();

        // 1. GlobalTransform-only fallback Camera (no Transform component: TransformSlot < 0, GlobalTransformSlot >= 0).
        var cam = app.World.Spawn(
            fakeCamera.Init(("order", 0), ("target", "window")),
            CoreComponents.GlobalTransform.Init(("matrix", TranslateMatrix(200f, 0f, 0f))));
        Assert.Null(app.World.Get(cam, CoreComponents.Transform));

        var originZone = app.World.Spawn(
            CoreComponents.SceneId.Init("origin_zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:gt10000001"),
                ("loadRadius", 15f),
                ("unloadRadius", 25f)));

        var farZone = app.World.Spawn(
            CoreComponents.SceneId.Init("far_zone"),
            CoreComponents.Transform.Init(("translation", new[] { 200f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:gt10000001"),
                ("loadRadius", 15f),
                ("unloadRadius", 25f)));

        for (var i = 0; i < 4; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("unloaded", app.World.Get(originZone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(farZone, WorldStreamingComponents.SubSceneState)!["state"]);
        var marker = app.World.FindBySceneId("far_zone/marker")!.Value;
        var markerMat = (float[])app.World.Get(marker, CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.Equal(203f, markerMat[3], 3);

        // 2. Direct ReadEntityMatrixInto parity with VolumeMath.MatrixOf for GlobalTransform-only and all-zero GlobalTransform entities.
        var gtOnly = app.World.Spawn(CoreComponents.GlobalTransform.Init(("matrix", TranslateMatrix(42f, -7f, 9f))));
        var zeroGtOnly = app.World.Spawn(CoreComponents.GlobalTransform.Init(("matrix", new float[12])));
        var mat = new float[12];

        WorldStreamingPlugin.ReadEntityMatrixInto(app.World, gtOnly, mat);
        Assert.Equal(VolumeMath.MatrixOf(app.World, gtOnly), mat);
        Assert.Equal(42f, mat[3]);

        WorldStreamingPlugin.ReadEntityMatrixInto(app.World, zeroGtOnly, mat);
        Assert.Equal(VolumeMath.MatrixOf(app.World, zeroGtOnly), mat);
        Assert.Equal(1f, mat[0]);
        Assert.Equal(0f, mat[3]);

        // 3. Explicit GlobalTransform on StreamingSource and SubScene takes precedence over local Transform when Transform is not dirty.
        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());
        app.Step(1.0 / 60.0); // propagates initial Transform so Transform is clean
        app.World.Insert(source, CoreComponents.GlobalTransform.Init(("matrix", TranslateMatrix(200f, 0f, 0f))));
        for (var i = 0; i < 3; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(farZone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("unloaded", app.World.Get(originZone, WorldStreamingComponents.SubSceneState)!["state"]);
    }

    [Fact]
    public async Task SameStepOuterAndNestedSubSceneUnloadReleasesSharedDependenciesWithoutLeak()
    {
        var texKind = AssetKindDefinition.DefineSync<string>(
            "game.texture",
            extensions: [".tex"],
            decode: static (bytes, _) => Encoding.UTF8.GetString(bytes));
        var texRefComp = ComponentDefinition.Define(
            "game.TexRef",
            ComponentSchema.Create(("tex", FieldSchema.AssetRef("game.texture"))));

        const string innerToml = """
            id = "sd10000002"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "game.TexRef" = 1

            [[entities]]
            id = "inner_prop"
            [entities.components."icicle.Transform"]
            translation = [1.0, 0.0, 0.0]
            [entities.components."game.TexRef"]
            tex = "game.texture:sd10000001"
            """;

        const string outerToml = """
            id = "sd10000003"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "icicle.Volume" = 1
            "icicle.SubScene" = 1
            "game.TexRef" = 1

            [[entities]]
            id = "outer_prop"
            [entities.components."icicle.Transform"]
            translation = [0.0, 0.0, 0.0]
            [entities.components."game.TexRef"]
            tex = "game.texture:sd10000001"

            [[entities]]
            id = "inner_sub"
            [entities.components."icicle.Transform"]
            translation = [0.0, 0.0, 0.0]
            [entities.components."icicle.Volume"]
            [entities.components."icicle.SubScene"]
            scene = "icicle.scene:sd10000002"
            loadRadius = 100.0
            unloadRadius = 120.0
            pin = true
            cascadeRelease = true
            """;

        const string siblingToml = """
            id = "sd10000004"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "game.TexRef" = 1

            [[entities]]
            id = "sib_prop"
            [entities.components."icicle.Transform"]
            translation = [2.0, 0.0, 0.0]
            [entities.components."game.TexRef"]
            tex = "game.texture:sd10000001"
            """;

        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Shared.tex"] = "id = \"sd10000001\"\npixels = 1\n",
            ["Assets/Inner.scene"] = innerToml,
            ["Assets/Outer.scene"] = outerToml,
            ["Assets/Sibling.scene"] = siblingToml,
        });
        var plugin = new PluginDefinition("game.shared_dep_unload", register: [texKind, texRefComp, src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var outer = app.World.Spawn(
            CoreComponents.SceneId.Init("outer"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:sd10000003"),
                ("loadRadius", 20f),
                ("unloadRadius", 30f),
                ("cascadeRelease", true)));

        for (var i = 0; i < 8; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        var innerEnt = app.World.FindBySceneId("outer/inner_sub")!.Value;
        Assert.Equal("loaded", app.World.Get(outer, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(innerEnt, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("game.texture:sd10000001")!.State);

        // Move far away so Outer and nested Inner complete unloading on the SAME Step!
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 500f, 0f, 0f })));
        app.Step(1.0 / 60.0); // Outer + Inner both finish unloading and queue batch CascadeRelease
        Assert.Equal("unloaded", app.World.Get(outer, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.False(app.World.Alive(innerEnt));

        app.Step(1.0 / 60.0); // ApplyPending commits queued releases
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:sd10000003")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:sd10000002")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("game.texture:sd10000001")!.State);

        // 2. Same-step unload of sibling SubScenes while a pinned third SubScene still holds Shared.tex keeps Shared.tex Ready.
        var subB = app.World.Spawn(
            CoreComponents.SceneId.Init("sub_b"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:sd10000004"),
                ("loadRadius", 20f),
                ("unloadRadius", 30f),
                ("cascadeRelease", true)));
        var subPinned = app.World.Spawn(
            CoreComponents.SceneId.Init("sub_pinned"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:sd10000002"),
                ("loadRadius", 20f),
                ("unloadRadius", 30f),
                ("pin", true),
                ("cascadeRelease", true)));

        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
        for (var i = 0; i < 8; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(outer, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(subB, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(subPinned, WorldStreamingComponents.SubSceneState)!["state"]);

        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 500f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:sd10000003")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.scene:sd10000004")!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("icicle.scene:sd10000002")!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("game.texture:sd10000001")!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledUnloadOfAFailedSceneCascadeReleasesItUnlessAnotherActiveSubSceneHoldsIt(bool anotherHolder)
    {
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Zone.scene"] = MakeSimpleZoneScene("cw10000001", 6),
        });
        var gated = new GatedAssetSource("game.gated", "Gated/", new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["Blocker.scene"] = Encoding.UTF8.GetBytes(MakeSimpleZoneScene("cw10000002", 1)),
        });
        gated.Gate("Blocker.scene");
        var plugin = new PluginDefinition("game.cancel_failed", register: [src, gated]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 1u),
            ("maxSpawnEntitiesPerStep", 64u),
            ("maxDespawnEntitiesPerStep", 1u),
            ("editModeStream", false));

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());
        var zone = app.World.Spawn(
            CoreComponents.SceneId.Init("zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:cw10000001"),
                ("loadRadius", 20f),
                ("unloadRadius", 40f),
                ("cascadeRelease", true)));
        Entity? holder = anotherHolder
            ? app.World.Spawn(
                CoreComponents.SceneId.Init("holder"),
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                VolumeComponents.Volume.Init(),
                WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:cw10000001"), ("pin", true)))
            : null;

        for (var i = 0; i < 5; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        if (holder is { } h0) Assert.Equal("loaded", app.World.Get(h0, WorldStreamingComponents.SubSceneState)!["state"]);

        // Leave range: the zone unloads one Entity per Step.
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 500f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);

        // The Scene fails to reload, and a pinned Sub-Scene whose load never finishes takes the only load slot.
        src.SetText("Assets/Zone.scene", "not a scene [[[");
        app.Assets.Reload("icicle.scene:cw10000001");
        await app.Assets.SettledAsync();
        var blocker = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:Gated/Blocker.scene"), ("pin", true)));
        app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Failed, app.Assets.GetInfo("icicle.scene:cw10000001")!.State);
        Assert.Equal("unloading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loading", app.World.Get(blocker, WorldStreamingComponents.SubSceneState)!["state"]);

        // Re-enter mid-unload: the Failed Scene cannot be respawned, so the unload finishes now and nothing re-requests it.
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal("unloaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Empty(app.World.Children(zone));
        app.Step(1.0 / 60.0);
        Assert.Equal(
            anotherHolder ? AssetState.Failed : AssetState.Released,
            app.Assets.GetInfo("icicle.scene:cw10000001")!.State);
        Assert.Equal("unloaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);

        gated.Release("Blocker.scene");
        await app.Assets.SettledAsync();
    }

    [Fact]
    public async Task CancelledUnloadOfAFailedSceneWithAFreeLoadSlotRetriesItInTheSameStepWithoutReleasingIt()
    {
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["Assets/Zone.scene"] = MakeSimpleZoneScene("cw10000003", 6),
        });
        var plugin = new PluginDefinition("game.cancel_failed_retry", register: [src]);

        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, plugin]));
        await app.StartAsync();

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 4u),
            ("maxSpawnEntitiesPerStep", 64u),
            ("maxDespawnEntitiesPerStep", 1u),
            ("editModeStream", false));

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());
        var zone = app.World.Spawn(
            CoreComponents.SceneId.Init("zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:cw10000003"),
                ("loadRadius", 20f),
                ("unloadRadius", 40f),
                ("cascadeRelease", true)));

        for (var i = 0; i < 3; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);

        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 500f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        var good = src.TryGetText("Assets/Zone.scene", out var text) ? text : throw new InvalidOperationException("Zone.scene is missing.");
        src.SetText("Assets/Zone.scene", "not a scene [[[");
        app.Assets.Reload("icicle.scene:cw10000003");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        Assert.Equal(AssetState.Failed, app.Assets.GetInfo("icicle.scene:cw10000003")!.State);
        Assert.Equal("unloading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);

        // The file is fixed without a reload: only a retry by the re-entering Sub-Scene can load it again.
        src.SetText("Assets/Zone.scene", good);
        var handle = app.Assets.Lookup("icicle.scene:cw10000003")!.Value;
        var cursor = app.Assets.Changes.End;
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal("loading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(AssetState.Loading, app.Assets.GetInfo("icicle.scene:cw10000003")!.State);

        for (var i = 0; i < 3; i++)
        {
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(6, app.World.Children(zone).Count);
        Assert.Empty(app.Assets.Changes.ReadSince(cursor, where: c => c.Handle == handle && c.Event == "released").Records);
    }
}
