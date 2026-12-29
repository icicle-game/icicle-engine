using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Render.VisibilityBuffer;

namespace Icicle.Render.Tests;

public sealed class TextureStreamingGpuTests
{
    private const ulong PageBytes = 5 * PagedTexture.SlotSize * PagedTexture.SlotSize;

    /// <summary>A floor and three walls around the camera, each under its own 1024 texel Texture: 342 pages in all.</summary>
    private static async Task<ScreenSpaceStage> RoomAsync(string path, ulong pages)
    {
        var stage = await ScreenSpaceStage.WithTextureBudgetAsync(path, pages * PageBytes);
        (Vector3 At, Vector3 Half)[] sides =
        [
            (new(0f, -0.1f, 0f), new(8f, 0.1f, 8f)),
            (new(0f, 2f, -8f), new(8f, 2f, 0.1f)),
            (new(-8f, 2f, 0f), new(0.1f, 2f, 8f)),
            (new(8f, 2f, 0f), new(0.1f, 2f, 8f)),
        ];
        for (var i = 0; i < sides.Length; i++)
        {
            var texture = stage.App.Assets.Create($"icicle.texture:side{i}", TexturePagesGpuTests.Noise(1024, 1024, SamplerKind.LinearRepeat, seed: i + 1, TextureColorSpace.Srgb));
            var parameters = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorTexture"] = $"icicle.texture:side{i}" };
            stage.App.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { sides[i].At.X, sides[i].At.Y, sides[i].At.Z })),
                MeshRendererComponents.MeshRenderer.Init(
                    ("mesh", stage.App.Assets.Create($"icicle.mesh:side{i}", BakedMesh.FromMeshData(Primitives.CreateBox(sides[i].Half.X, sides[i].Half.Y, sides[i].Half.Z)))),
                    ("material", stage.App.Assets.Create($"icicle.material:side{i}", MaterialData.Create(BuiltInShadingModels.Unlit, parameters)))));
        }
        stage.LookFrom(new(0f, 1.7f, 4f), new(0f, 1f, -8f));
        return stage;
    }

    private static async Task<(int Total, int Wanted, int Resident, bool Feedback)> StreamingAsync(ScreenSpaceStage stage)
    {
        var report = (JsonObject)(await CallRpcAsync(stage.App, "render.residency"))!;
        var streaming = report["textureStreaming"]!;
        return ((int)streaming["pages"]!["total"]!, (int)streaming["pages"]!["wanted"]!, (int)streaming["pages"]!["resident"]!, (bool)streaming["feedback"]!);
    }

    // The place of a page in the cache shifts how the filter rounds; a page that is missing changes far more in a Texture of noise.
    private static void AssertSame(RgbaImage expected, RgbaImage actual) =>
        Assert.InRange(expected.Pixels.Zip(actual.Pixels, static (a, b) => Math.Abs(a - b)).Max(), 0, 2);

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task AViewLooksTheSameWhenOnlyWhatItSamplesFits(string path)
    {
        await using var roomy = await RoomAsync(path, 400);
        var whole = await roomy.ShootAsync();
        Assert.Equal((4 * 85, 4 * 85, 4 * 85, false), await StreamingAsync(roomy));

        await using var tight = await RoomAsync(path, 150);
        var streamed = await tight.ShootAsync();

        var (total, wanted, resident, feedback) = await StreamingAsync(tight);
        Assert.Equal((4 * 85, true), (total, feedback));
        Assert.InRange(wanted, 10, 145);
        Assert.InRange(resident, wanted, 146);
        AssertSame(whole, streamed);

        // Another part of the room takes the place of the first one, and that comes back.
        tight.LookFrom(new(0f, 1.7f, 0f), new(-8f, 1f, 3f));
        roomy.LookFrom(new(0f, 1.7f, 0f), new(-8f, 1f, 3f));
        AssertSame(await roomy.ShootAsync(), await tight.ShootAsync());
        tight.LookFrom(new(0f, 1.7f, 4f), new(0f, 1f, -8f));
        AssertSame(whole, await tight.ShootAsync());
    }

    [Fact]
    public async Task WhereEvenThatIsTooMuchTheSceneIsDrawnWithCoarserLevels()
    {
        await using var roomy = await RoomAsync(VisibilityBufferRenderer.PathId, 400);
        await using var tiny = await RoomAsync(VisibilityBufferRenderer.PathId, 16);

        var (whole, coarse) = (await roomy.ShootAsync(), await tiny.ShootAsync());

        var (_, wanted, resident, feedback) = await StreamingAsync(tiny);
        // Beside the tails and the Environment Map, which stay.
        Assert.Equal((6, true), (resident, feedback));
        Assert.True(wanted > resident);
        // Noise averages out to the same color.
        Assert.InRange(whole.Pixels.Average(static p => (double)p) - coarse.Pixels.Average(static p => (double)p), -4, 4);
        Assert.True(whole.Pixels.Zip(coarse.Pixels, static (a, b) => Math.Abs(a - b)).Average() > 1);
        // It holds still.
        Assert.Equal(coarse.Pixels, (await tiny.ShootAsync()).Pixels);
    }
}
