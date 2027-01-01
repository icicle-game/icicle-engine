using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Particles;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;

namespace Icicle.Render.Tests;

public sealed class SceneViewGpuTests
{
    private static readonly Vector3 ToSun = new(0.3f, 1f, 0.2f);

    [Fact]
    public async Task BouncedLightStaysAroundThePlayerWhileAMonitorShowsAnotherPlace()
    {
        await using var stage = await ScreenSpaceStage.SunlitAsync("icicle.forwardPlus", ToSun);
        stage.Box("floor", new(0f, -0.1f, 0f), new(12f, 0.1f, 12f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.Box("wall", new(-3f, 2f, 0f), new(0.2f, 2f, 6f), BuiltInShadingModels.Pbr, new(0.9f, 0f, 0f));
        stage.App.World.InsertResource(GiPlugin.GlobalIllumination, ("enabled", 1u), ("preset", "test"));
        await stage.ShowAsync(ViewMode.GiIrradiance);
        // The sky gives no red, so all of it comes from the wall.
        async Task<double> RedAsync()
        {
            for (var i = 0; i < 20; i++) stage.App.Step(1.0 / 60.0);
            return (await stage.ShootAsync()).Pixels.Where(static (_, i) => i % 4 == 0).Average(static value => (double)value);
        }
        var alone = await RedAsync();

        stage.App.World.Spawn(new Transform(new(500f, 2f, 0f)), new Projection(), new Camera { Target = CameraTarget.Image, Width = 16, Height = 16 });
        var watched = await RedAsync();

        Assert.True(alone > 1.0 && Math.Abs(watched - alone) < 0.1 * alone, $"{alone} became {watched}.");
    }

    /// <summary>Forward+ under another name stands for the 3D path of a game: its picture has the same grass and the same water.</summary>
    [Fact]
    public async Task A3DPathOfAGameShowsWhatTheBuiltInOnesDo()
    {
        var game = new PluginDefinition("game", register: [new RenderPathEntry(ForwardPlusRenderer.DefaultPath with { Id = "game.path" })]);
        async Task<byte[]> DrawnByAsync(string path)
        {
            await using var stage = await ScreenSpaceStage.SunlitAsync(path, ToSun, plugins: [game, PlantsPlugin.Instance, WaterPlugin.Instance, ParticlePlugin.Plugin]);
            var assets = stage.App.Assets;
            var red = MaterialData.Create(BuiltInShadingModels.Unlit, new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(1.0, 0.0, 0.0, 1.0) });
            var grass = new PlantKind { Name = "Grass", PerSquareMeter = 12f, Range = 20f, Material = "icicle.material:#red" };
            assets.Create("icicle.material:#red", red);
            stage.App.World.Spawn(new Transform(), new Terrain { Heights = assets.Create("icicle.terrain:#ground", new TerrainField(64)) },
                new Plants { Paint = assets.Create("icicle.plants:#paint", new PlantField(64, [grass]).Paint(0, Vector2.Zero, 200f, 1f)) });
            stage.App.World.Spawn(new Transform(new(3f, -1f, 0f)), new Volume { HalfExtents = new(2f, 1.2f, 4f) }, new Water());
            stage.LookFrom(new(0f, 3f, 6f), Vector3.Zero);
            for (var i = 0; i < 5; i++) stage.App.Step(1.0 / 60.0);
            Assert.Contains("icicle.particles.render", Renderer.Of(stage.App).Paths[path].Features);
            return (await stage.ShootAsync()).Pixels;
        }
        Assert.Equal(await DrawnByAsync("icicle.forwardPlus"), await DrawnByAsync("game.path"));
    }
}
