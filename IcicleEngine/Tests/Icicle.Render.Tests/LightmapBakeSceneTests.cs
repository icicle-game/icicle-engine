using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

namespace Icicle.Render.Tests;

/// <summary>What <c>lightmap.bake</c> reads out of a Scene: the lights, Materials and sky it sees are the ones the screen shows.</summary>
public sealed class LightmapBakeSceneTests
{
    private const float Tolerance = 1e-4f;

    private sealed class CpuHost : IHost
    {
        public string Name => "test-cpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
    }

    private sealed class Stage : IAsyncDisposable
    {
        public required App App { get; init; }
        public required uint Box { get; init; }
        public required uint White { get; init; }
        public required Entity Floor { get; init; }

        public World World => App.World;

        public static async Task<Stage> CreateAsync(params ShadingModelDefinition[] models)
        {
            var app = App.Create(new AppOptions(
                Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, LightmapBakePlugin.Plugin, new PluginDefinition("test.models", register: [.. models])],
                Host: new CpuHost()));
            await app.StartAsync();
            app.World.InsertObjectResource(SceneLightingResources.SceneLighting, new Lighting([0f, 1f, 0f], [0f, 0f, 0f], [0f, 0f, 0f], [0f, 0f, 0f]));
            var box = app.Assets.Create("icicle.mesh:stage_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var white = app.Assets.Create("icicle.material:stage_white", Pbr((1f, 1f, 1f)));
            var floor = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, -0.1f, 0f }), ("scale", new[] { 2f, 0.2f, 2f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", box), ("material", white)),
                LightmapPlugin.LightmapStatic.Init());
            return new Stage { App = app, Box = box, White = white, Floor = floor };
        }

        public Entity SpawnBox(Vector3 at, Vector3 size, uint material, params ComponentInit[] more) => World.Spawn(
        [
            CoreComponents.Transform.Init(("translation", new[] { at.X, at.Y, at.Z }), ("scale", new[] { size.X, size.Y, size.Z })),
            MeshRendererComponents.MeshRenderer.Init(("mesh", Box), ("material", material)),
            LightmapPlugin.LightmapStatic.Init(("receiveLightmap", 0u)),
            .. more,
        ]);

        /// <summary>Mean light baked into the middle of the floor's top face.</summary>
        public Vector3 BakeFloor(bool direct, int bounces = 0, bool step = true)
        {
            if (step) App.Step(1.0 / 60.0);
            var baked = LightmapBaker.Bake(LightmapPlugin.ReadScene(App) with
            {
                Settings = new LightmapBakeSettings { AtlasSize = 64, TexelsPerUnit = 8, Samples = 32, Bounces = bounces, BakeDirect = direct, Denoise = false },
            });
            var place = baked.Allocations[Floor.Raw];
            var (st, atlas) = (place.St, baked.Atlases[place.Atlas]);
            // Primitives.CreateBox puts the top face at u in [1/3, 2/3], v in [1/2, 1].
            var x = (int)((st.OffsetU + 0.5f * st.ScaleU) * atlas.Size);
            var y = (int)((st.OffsetV + 0.75f * st.ScaleV) * atlas.Size);
            var sum = Vector3.Zero;
            for (var dy = -1; dy <= 0; dy++)
                for (var dx = -1; dx <= 0; dx++)
                    sum += new Vector3(atlas.Linear.AsSpan(((y + dy) * atlas.Size + x + dx) * 3, 3));
            return sum / 4f;
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private static JsonArray Vec(params double[] values) => new([.. values.Select(static v => (JsonNode?)JsonValue.Create(v))]);

    private static MaterialData Pbr((double R, double G, double B) color, AlphaMode alpha = AlphaMode.Opaque, params (string Key, JsonNode Value)[] more)
    {
        var p = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = Vec(color.R, color.G, color.B, 1.0) };
        foreach (var (k, v) in more) p[k] = v;
        return MaterialData.Create(BuiltInShadingModels.Pbr, p, new RenderState { AlphaMode = alpha });
    }

    private static MaterialData Glow((double R, double G, double B) color) => MaterialData.Create(
        BuiltInShadingModels.Unlit,
        new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = Vec(color.R, color.G, color.B, 1.0) });

    private static void Near(Vector3 expected, Vector3 actual) =>
        Assert.True(Vector3.Distance(expected, actual) <= Tolerance, $"Expected {expected}, got {actual}.");

    [Fact]
    public async Task ABakeBetweenStepsSeesTheSceneAsItIsNow()
    {
        await using var stage = await Stage.CreateAsync();
        Entity Rig(float y) => stage.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 0f, y, 0f })));
        // Each hangs one meter under a rig that a Step has already placed.
        var lampRig = Rig(3f);
        var screenRig = Rig(2f);
        Near(Vector3.Zero, stage.BakeFloor(direct: true));
        stage.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, -1f, 0f })),
            CoreComponents.ChildOf.Init(("parent", lampRig)),
            LightingComponents.PointLight.Init(("intensity", 10f), ("range", 10f), ("castShadows", 1u)));
        var lit = stage.BakeFloor(direct: true, step: false);
        Assert.True(lit.X > 0.1f, $"The lamp two meters above the floor gave {lit}.");
        Near(lit, stage.BakeFloor(direct: true));

        stage.SpawnBox(new Vector3(0f, -1f, 0f), new Vector3(2f, 0.1f, 2f), stage.White, CoreComponents.ChildOf.Init(("parent", screenRig)));
        Near(Vector3.Zero, stage.BakeFloor(direct: true, step: false));
        Near(Vector3.Zero, stage.BakeFloor(direct: true));

        // The lamp moves between the screen and the floor with its rig.
        stage.World.Insert(lampRig, CoreComponents.Transform.Init(("translation", new[] { 0f, 1.5f, 0f })));
        Assert.True((stage.BakeFloor(direct: true, step: false)).X > lit.X, "The bake used the lamp's old place.");
    }

    [Fact]
    public async Task AMeshThatCannotShowALightmapGetsNoneAndIsNamed()
    {
        await using var stage = await Stage.CreateAsync();
        var plain = stage.App.Assets.Create("icicle.mesh:Assets/plain.glb#mesh/Box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)) with { Uv1 = null });
        var box = stage.World.Spawn(new Transform(new Vector3(0f, 1f, 0f)), new MeshRenderer { Mesh = plain, Material = stage.White }, new LightmapStatic());
        stage.App.Step(1.0 / 60.0);

        Assert.Equal(1, LightmapPlugin.Bake(stage.App, new LightmapBakeOverrides { AtlasSize = 32, Samples = 1 }).BakedEntities);
        Assert.False(stage.World.Has<BakedLightmap>(box));
        Assert.True(stage.World.Has<BakedLightmap>(stage.Floor));
        var said = Assert.Single(stage.App.Log.Read(minLevel: LogLevel.Warn).Records).Message;
        Assert.Contains("no lightmap: Assets/plain.glb. Add \"lightmapUvs = true\"", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GlassNeitherBlocksNorReflectsBakedLight()
    {
        await using var stage = await Stage.CreateAsync();
        stage.World.InsertObjectResource(SceneLightingResources.SceneLighting, new Lighting([0f, 1f, 0f], [3f, 3f, 3f], [0.5f, 0.5f, 0.5f], [0.5f, 0.5f, 0.5f]));
        var open = stage.BakeFloor(direct: true, bounces: 1);

        var glass = stage.App.Assets.Create("icicle.material:glass", Pbr((1, 0, 0), AlphaMode.Blend, ("emissiveFactor", Vec(9, 0, 0))));
        var pane = stage.SpawnBox(new Vector3(0f, 1f, 0f), new Vector3(4f, 0.1f, 4f), glass);
        Near(open, stage.BakeFloor(direct: true, bounces: 1));

        stage.World.Insert(pane, MeshRendererComponents.MeshRenderer.Init(("mesh", stage.Box), ("material", stage.White)));
        Assert.True((stage.BakeFloor(direct: true, bounces: 1)).X < 0.5f * open.X);
    }

    [Theory]
    [InlineData("point")]
    [InlineData("spot")]
    public async Task ALightThatCastsNoShadowsShinesThroughAWallInTheBakedDirectLight(string kind)
    {
        await using var stage = await Stage.CreateAsync();
        Entity Light(bool castShadows) => stage.World.Spawn(
            CoreComponents.Transform.Init(
                ("translation", new[] { 0f, 2f, 0f }),
                ("rotation", new[] { -MathF.Sin(MathF.PI / 4f), 0f, 0f, MathF.Cos(MathF.PI / 4f) })),
            kind == "point" ? new PointLight { CastShadows = castShadows } : new SpotLight { CastShadows = castShadows });

        var light = Light(false);
        var open = stage.BakeFloor(direct: true);
        Assert.True(open.X > 0.1f, $"The light must reach the open floor, got {open}.");

        stage.SpawnBox(new Vector3(0f, 1f, 0f), new Vector3(4f, 0.1f, 4f), stage.White);
        Near(open, stage.BakeFloor(direct: true));

        stage.World.Despawn(light);
        Light(true);
        Near(Vector3.Zero, stage.BakeFloor(direct: true));
    }

    [Fact]
    public async Task IndirectLightStaysBehindAWallEvenFromALightThatCastsNoShadows()
    {
        await using var stage = await Stage.CreateAsync();
        stage.SpawnBox(new Vector3(0f, 1f, 0f), new Vector3(40f, 0.1f, 40f), stage.White);
        stage.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 2f, 0f })),
            LightingComponents.PointLight.Init(("intensity", 100f), ("range", 50f), ("castShadows", 0u)));
        Near(Vector3.Zero, stage.BakeFloor(direct: false, bounces: 2));
    }

    [Fact]
    public async Task OnlySkyThatHoldsEverywhereIsBaked()
    {
        await using var stage = await Stage.CreateAsync();
        static ComponentInit Sky(float level) => LightingComponents.SkyEnvironment.Init(
            ("mode", "solid"),
            ("zenithColor", new[] { level, level, level }),
            ("horizonColor", new[] { level, level, level }),
            ("groundColor", new[] { level, level, level }));
        stage.World.Spawn(Sky(0.25f));
        // With no camera the screen looks from the origin, inside this Volume.
        stage.World.Spawn(VolumeComponents.Volume.Init(("halfExtents", new[] { 2f, 2f, 2f })), Sky(4f));
        stage.App.Step(1.0 / 60.0);
        Assert.Equal(4f, LightingComponents.ExtractFromWorld(stage.World).Lighting.Sky[0]);
        Near(new Vector3(0.25f), stage.BakeFloor(direct: false));

        // A Volume without limits holds everywhere, so it does count.
        stage.World.Spawn(
            VolumeComponents.Volume.Init(("flags", (uint)(VolumeFlags.Enabled | VolumeFlags.Unbound))),
            Sky(0.75f));
        Near(new Vector3(0.75f), stage.BakeFloor(direct: false));
    }

    [Fact]
    public async Task AnOverrideWhoseMaterialIsNotLoadedLeavesTheOldMaterialInTheBake()
    {
        await using var stage = await Stage.CreateAsync();
        var glow = stage.App.Assets.Create("icicle.material:glow", Glow((0, 5, 0)));
        var missing = stage.App.Assets.Load("icicle.material:not_there");
        var red = stage.App.Assets.Create("icicle.material:red_glow", Glow((5, 0, 0)));
        var lamp = stage.SpawnBox(new Vector3(0f, 1f, 0f), new Vector3(1f, 0.1f, 1f), glow);
        void Override(uint from, uint to) => stage.World.Insert(lamp, MeshRendererComponents.MaterialOverrides.Init(
            ("from", new uint[] { from, 0, 0, 0, 0, 0, 0, 0 }),
            ("to", new uint[] { to, 0, 0, 0, 0, 0, 0, 0 })));

        var before = stage.BakeFloor(direct: false);
        Assert.True(before.Y > 0.1f && before.X == 0f, $"The lamp must shine green, got {before}.");
        Override(glow, missing);
        Near(before, stage.BakeFloor(direct: false));
        Override(glow, red);
        var swapped = stage.BakeFloor(direct: false);
        Assert.True(swapped.X > 0.1f && swapped.Y == 0f, $"The lamp must shine red, got {swapped}.");
    }

    [Fact]
    public async Task ATextureOnTheSecondUvSetIsReadThereByTheBake()
    {
        await using var stage = await Stage.CreateAsync();
        // Left half red, right half green. UV0 covers the whole texture on each box face; the bottom face has UV1 in the right half.
        var pixels = new byte[4 * 4 * 4];
        for (var i = 0; i < 16; i++) (i % 4 < 2 ? new byte[] { 255, 0, 0, 255 } : [0, 255, 0, 255]).CopyTo(pixels, i * 4);
        stage.App.Assets.Create("icicle.texture:halves", new BakedTexture
        {
            ColorSpace = TextureColorSpace.Linear,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.NearestClamp,
            SourceSize = (4, 4),
            Width = 4,
            Height = 4,
            Levels = [pixels],
        });
        uint Lamp(string name, int uvSet) => stage.App.Assets.Create($"icicle.material:{name}", Pbr(
            (0, 0, 0),
            AlphaMode.Opaque,
            ("emissiveFactor", Vec(5, 5, 5)),
            ("emissiveTexture", JsonValue.Create("icicle.texture:halves")),
            ("emissiveTextureTexCoord", JsonValue.Create(uvSet))));

        var lamp = stage.SpawnBox(new Vector3(0f, 1f, 0f), new Vector3(1f, 0.1f, 1f), Lamp("uv0", 0));
        var first = stage.BakeFloor(direct: false);
        Assert.True(first.X > 0.1f && first.Y > 0.1f, $"UV0 shows both halves, got {first}.");
        stage.World.Insert(lamp, MeshRendererComponents.MeshRenderer.Init(("mesh", stage.Box), ("material", Lamp("uv1", 1))));
        var second = stage.BakeFloor(direct: false);
        Assert.True(second.X < 0.01f && second.Y > 0.1f, $"UV1 shows only the green half, got {second}.");
    }

    [Fact]
    public async Task AShadingModelsOwnIndirectSurfaceIsTheOneBaked()
    {
        var model = ShadingModelDefinition.Define(new ShadingModelOptions
        {
            Id = "test.lantern",
            Shader = BuiltInShadingModels.Unlit.Shader,
            Schema = [new("glow", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0) }))],
            GiSurface = static p => new GiSurfaceMaterial { BaseColor = (0f, 0f, 0f), Emissive = (0f, 0f, (float)p["glow"]!.GetValue<double>()) },
        });
        await using var stage = await Stage.CreateAsync(model);
        var lantern = stage.App.Assets.Create("icicle.material:lantern", MaterialData.Create(
            model,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["glow"] = JsonValue.Create(5.0) }));
        stage.SpawnBox(new Vector3(0f, 1f, 0f), new Vector3(1f, 0.1f, 1f), lantern);
        var lit = stage.BakeFloor(direct: false);
        Assert.True(lit.Z > 0.1f && lit.X == 0f && lit.Y == 0f, $"The lantern must shine blue, got {lit}.");
    }
}
