using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using static Icicle.Tests.Rpc;

namespace Icicle.Importers.Tests;

/// <summary>What a bake writes beside the Scene, and what stands in the Scene then.</summary>
public sealed class BakedLightingFileTests
{
    private const string Scene = "Assets/room.scene";
    private const string Lighting = "Assets/room.lighting";
    private const string Ref = "icicle.bakedLighting:" + Lighting;

    private sealed class CpuHost : IHost
    {
        public string Name => "test-cpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
    }

    private static async Task<(App App, Entity Floor)> StartAsync(MemoryAssetSource files)
    {
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, LightmapBakePlugin.Plugin, ImportersPlugin.Instance, new PluginDefinition("test.files", register: [files])],
            Host: new CpuHost(),
            Mode: AppMode.Edit));
        await app.StartAsync();
        var box = app.Assets.Create("icicle.mesh:Assets/box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        var white = app.Assets.Create("icicle.material:Assets/white", MaterialData.Create(
            BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(1.0, 1.0, 1.0, 1.0) }));
        app.World.Spawn(new DirectionalLight { Intensity = 2f }, new Transform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, -1.2f)));
        var floor = app.World.Spawn(
            CoreComponents.SceneId.Init("floor"),
            new Transform(Vector3.Zero, Quaternion.Identity, new Vector3(2f, 0.2f, 2f)),
            new MeshRenderer { Mesh = box, Material = white },
            new LightmapStatic());
        app.Step(1.0 / 60.0);
        return (app, floor);
    }

    private static async Task<JsonObject> BakeAsync(App app, bool inFile = true, int samples = 4)
    {
        var asked = new JsonObject { ["atlasSize"] = 32, ["samples"] = samples, ["bakeDirect"] = true };
        if (inFile) asked["scene"] = Scene;
        var answer = (JsonObject)(await CallRpcAsync(app, "lightmap.bake", asked))!;
        app.Step(1.0 / 60.0);
        return answer;
    }

    private static async Task<float[]> LightAsync(App app)
    {
        var answer = await CallRpcAsync(app, "lightmap.sample_probe", new JsonObject { ["position"] = new JsonArray(0.0, 1.0, 0.0) });
        return [.. answer!["irradiance"]!.AsArray().Select(static v => v!.GetValue<float>())];
    }

    private static BakedLighting In(MemoryAssetSource files) => BakedLighting.Decode(files.ReadAsync(Lighting).Result);

    [Fact]
    public async Task AFileGivesBackExactlyTheLightThatWasWritten()
    {
        var files = new MemoryAssetSource("test.files", new Dictionary<string, byte[]>());
        var (app, floor) = await StartAsync(files);
        await using (app)
        {
            await BakeAsync(app);
            var light = await LightAsync(app);
            Assert.True(light[0] > 0.01f, $"The probe above the floor is dark: {light[0]}.");
            var shown = app.World.Get<BakedLightmap>(floor);
            var page = app.Assets.GetData<BakedLighting>(shown.Lighting)!.Find<LightmapPage>(shown.Atlas)!;

            app.Assets.Reload(Ref);
            await app.Assets.SettledAsync();
            app.Step(1.0 / 60.0);
            var read = app.Assets.GetData<BakedLighting>(shown.Lighting)!.Find<LightmapPage>(shown.Atlas)!;
            Assert.NotSame(page, read);
            Assert.Equal(page.MaxRange, read.MaxRange);
            Assert.Equal(page.Texture.Levels, read.Texture.Levels);
            Assert.Equal(light, await LightAsync(app));
        }
    }

    [Fact]
    public async Task TheSameSceneGivesTheSameFileAndAnotherBakeLeavesNothingOfTheLast()
    {
        var files = new MemoryAssetSource("test.files", new Dictionary<string, byte[]>());
        var (app, floor) = await StartAsync(files);
        await using (app)
        {
            await BakeAsync(app);
            var first = await files.ReadAsync(Lighting);
            var name = app.World.Get<BakedLightmap>(floor).Atlas;
            await BakeAsync(app);
            Assert.Equal(first, await files.ReadAsync(Lighting));
            Assert.Equal(name, app.World.Get<BakedLightmap>(floor).Atlas);

            await BakeAsync(app, samples: 9);
            var shown = app.World.Get<BakedLightmap>(floor);
            Assert.NotEqual(name, shown.Atlas);
            Assert.Equal([shown.Atlas, app.World.Resource<LightmapGI>().Probes], In(files).Parts.Keys.Order(), EqualityComparer<uint>.Default);
            Assert.Equal([Lighting, Lighting + ".import"], (await files.ListAsync()).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task ABakeKeepsTheReflectionsThatProbesStillShowAndClearingTakesTheRestOutOfTheFile()
    {
        var files = new MemoryAssetSource("test.files", new Dictionary<string, byte[]>());
        var (app, _) = await StartAsync(files);
        await using (app)
        {
            static BakedEnvMap Map(float light) => EnvMapCache.BakeCubemapEnvMap([.. Enumerable.Range(0, 6).Select(_ => Enumerable.Repeat(light, 3 * 16 * 16).ToArray())], 16);
            var (shown, forgotten) = (Map(0.5f), Map(0.25f));
            await app.Assets.WriteFileAsync(Lighting, new BakedLighting([shown, forgotten]).Encode(), create: true);
            var probe = app.World.Spawn(new Transform(), new ReflectionProbe(), new BakedReflection { Lighting = app.Assets.Load(Ref), Map = BakedLighting.NameOf(shown) });

            await BakeAsync(app);
            Assert.Equal([BakedLighting.NameOf(shown)], In(files).Parts.Where(static part => part.Value is BakedEnvMap).Select(static part => part.Key));
            Assert.Equal(3, In(files).Parts.Count);

            await CallRpcAsync(app, "lightmap.clear", new JsonObject { ["scene"] = Scene });
            Assert.Equal(BakedLighting.NameOf(shown), Assert.Single(In(files).Parts).Key);
            Assert.True(app.World.Has<BakedReflection>(probe));

            await CallRpcAsync(app, "render.clear_reflection_probes", new JsonObject { ["scene"] = Scene });
            Assert.Empty(In(files).Parts);
            app.Step(1.0 / 60.0);
            Assert.False(app.World.Has<BakedReflection>(probe));
            Assert.Empty(app.Log.Read(minLevel: LogLevel.Error).Records);
        }
    }

    [Fact]
    public async Task TheInverseOpsOfABakePutTheSceneBack()
    {
        var files = new MemoryAssetSource("test.files", new Dictionary<string, byte[]>());
        var (app, floor) = await StartAsync(files);
        await using (app)
        {
            var before = await CallRpcAsync(app, "world.hash");
            var baked = await BakeAsync(app);
            var undone = await CallRpcAsync(app, "world.apply", new JsonObject { ["ops"] = baked["inverse"]!.DeepClone() });
            Assert.False(app.World.Has<BakedLightmap>(floor));
            Assert.Equal(before!["hash"]!.GetValue<string>(), (await CallRpcAsync(app, "world.hash"))!["hash"]!.GetValue<string>());
            await CallRpcAsync(app, "world.apply", new JsonObject { ["ops"] = undone!["inverse"]!.DeepClone() });
            Assert.True(app.World.Has<BakedLightmap>(floor));
        }
    }

    [Fact]
    public async Task ABakeWithoutTheSceneShowsButASceneWithItCannotBeSaved()
    {
        var files = new MemoryAssetSource("test.files", new Dictionary<string, byte[]>());
        var (app, _) = await StartAsync(files);
        await using (app)
        {
            await BakeAsync(app, inFile: false);
            Assert.True((await LightAsync(app))[0] > 0.01f);
            Assert.Empty(await files.ListAsync());
            var error = Assert.Throws<SceneError>(() => SceneCodec.SaveScene(app));
            Assert.Contains("icicle.bakedLighting:#baked", error.Message);
        }
    }

    [Theory]
    [InlineData("Assets/room", "must end in .scene")]
    [InlineData("../room.scene", "is invalid")]
    public async Task ABakeRefusesWhatNamesNoScene(string scene, string why)
    {
        var (app, _) = await StartAsync(new MemoryAssetSource("test.files", new Dictionary<string, byte[]>()));
        await using (app)
        {
            foreach (var method in new[] { "lightmap.bake", "lightmap.clear", "render.clear_reflection_probes" })
                Assert.Contains(why, (await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, method, new JsonObject { ["scene"] = scene }))).Message);
        }
    }

    [Fact]
    public async Task ClearingASceneThatWasNeverBakedMakesNoFile()
    {
        var files = new MemoryAssetSource("test.files", new Dictionary<string, byte[]>());
        var (app, _) = await StartAsync(files);
        await using (app)
        {
            foreach (var method in new[] { "lightmap.clear", "render.clear_reflection_probes" })
                await CallRpcAsync(app, method, new JsonObject { ["scene"] = Scene });
            Assert.Empty(await files.ListAsync());
        }
    }

    [Fact]
    public void AFileThatIsNotWholeIsRefused()
    {
        var whole = new BakedLighting([new[] { new LightmapProbeGrid((0f, 0f, 0f), (1f, 1f, 1f), (1, 1, 1), [0.25f, 0.5f, 0.75f]) }]).Encode();
        var grid = Assert.IsType<LightmapProbeGrid[]>(Assert.Single(BakedLighting.Decode(whole).Parts).Value);
        Assert.Equal([0.25f, 0.5f, 0.75f], grid[0].Irradiance);
        for (var length = 0; length < whole.Length; length++) Assert.Throws<InvalidDataException>(() => BakedLighting.Decode(whole[..length]));
        Assert.Throws<InvalidDataException>(() => BakedLighting.Decode([.. whole, 0]));
        for (var at = 0; at < whole.Length; at++)
        {
            var broken = whole.ToArray();
            broken[at] ^= 0x40;
            Assert.Throws<InvalidDataException>(() => BakedLighting.Decode(broken));
        }
    }
}
