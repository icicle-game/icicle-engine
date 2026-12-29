using System.Numerics;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.VisibilityBuffer;
using static Icicle.Render.Tests.ScreenSpaceStage;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class SunShadowGpuTests
{
    /// <summary>From -X, 45 degrees up: a thing casts a shadow as long as it is high towards +X.</summary>
    private static readonly Vector3 ToSun = new(-1f, 1f, 0f);

    private static async Task<ScreenSpaceStage> FieldAsync(string path, params (string, object?)[] sun)
    {
        var stage = await SunlitAsync(path, ToSun, sun);
        stage.Box("field", new(0f, -0.1f, -200f), new(100f, 0.1f, 250f), BuiltInShadingModels.Pbr, new(0.8f));
        return stage;
    }

    private static void AssertShade(string what, float shaded, float lit) =>
        Assert.True(shaded < 0.5f * lit && lit > 100f, $"{what}: {shaded} in the shadow, {lit} beside it.");

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task ThingsFarAwayAndThinThingsNearByCastShadowsInOnePicture(string path)
    {
        await using var stage = await FieldAsync(path);
        stage.Box("tower", new(0f, 5f, -80f), new(2.5f, 5f, 2.5f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.Box("stick", new(-0.5f, 0.5f, -3f), new(0.02f, 0.5f, 0.02f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.LookFrom(new(0f, 6f, 0f), new(0f, 2f, -80f));
        var far = await stage.ShootAsync();
        AssertShade("The tower 80 m away", Pixel(far, stage.At(new(8f, 0f, -80f))).X, Pixel(far, stage.At(new(20f, 0f, -80f))).X);

        stage.LookFrom(new(0f, 1f, -2f), new(0f, 0f, -3f));
        var near = await stage.ShootAsync();
        AssertShade("The 4 cm stick", Pixel(near, stage.At(new(0f, 0f, -3f))).X, Pixel(near, stage.At(new(0f, 0f, -3.08f))).X);
        AssertShade("The 4 cm stick", Pixel(near, stage.At(new(0f, 0f, -3f))).X, Pixel(near, stage.At(new(0f, 0f, -2.92f))).X);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task AShadowThatRunsIntoTheDistanceHasNoGapsAndFadesOutAtItsEnd(string path)
    {
        await using var stage = await FieldAsync(path, ("shadowDistance", 100f));
        stage.Box("wall", new(-6f, 3f, -200f), new(0.5f, 3f, 200f), BuiltInShadingModels.Pbr, new(0.8f));
        // The shadow lies from x = -5.5 to x = 0.5.
        foreach (var (lookAt, from, to) in new[] { (-10f, -6f, -20f), (-100f, -20f, -89f) })
        {
            stage.LookFrom(new(0f, 8f, 0f), new(0f, 0f, lookAt));
            var image = await stage.ShootAsync();
            for (var z = from; z > to; z -= 0.25f)
                AssertShade($"[{path}] {-z} m away", Pixel(image, stage.At(new(-2.5f, 0f, z))).X, Pixel(image, stage.At(new(3.5f, 0f, z))).X);
            if (to > -80f) continue;
            var (within, beyond) = (Pixel(image, stage.At(new(-2.5f, 0f, -85f))).X, Pixel(image, stage.At(new(-2.5f, 0f, -110f))).X);
            Assert.True(beyond > 2f * within, $"[{path}] The shadow is {within} at 85 m and {beyond} at 110 m, where none is drawn.");
        }
    }

    /// <summary>A square of 20 m that faces +Z, and a simplified version of it that is off by <paramref name="offset"/> towards +Z.</summary>
    private static BakedMesh Simplified(float offset, float radius)
    {
        var fine = Primitives.CreateQuad(20f, 20f);
        var coarse = (float[])fine.Positions.Clone();
        for (var i = 2; i < coarse.Length; i += 3) coarse[i] += offset;
        // Center and radius, those of the level above, own error, that of the level above, flags, pages.
        uint[] Level(float own, float above, uint flags) =>
            [0, 0, 0, F(radius), 0, 0, 0, F(radius), F(own), F(above), flags, 0xffff0000u];
        static uint F(float value) => BitConverter.SingleToUInt32Bits(value);
        return new BakedMesh
        {
            Bounds = [-10f, -10f, -1f, 10f, 10f, 1f],
            Sections = [new MeshSection(0, ClusterCount: 2, LeafClusterCount: 1)],
            BakedSections = [new BakedMeshSection("", 0, 2, 1)],
            Clusters = [0u, 0u, 4u, 2u, 4u, 6u, 4u, 2u],
            ClusterBounds = [.. fine.ClusterBounds, .. fine.ClusterBounds],
            ClusterLod = [.. Level(0f, MathF.Abs(offset), 0x100u), .. Level(MathF.Abs(offset), -1f, 0x201u)],
            ClusterVertices = [0u, 1u, 2u, 3u, 4u, 5u, 6u, 7u],
            ClusterTriangles = [.. fine.ClusterTriangles, .. fine.ClusterTriangles],
            Positions = [.. fine.Positions, .. coarse],
            Normals = [.. fine.Normals, .. fine.Normals],
            Attributes = [.. fine.Attributes, .. fine.Attributes],
            Uv1 = [.. fine.Uv1!, .. fine.Uv1!],
        };
    }

    [Theory]
    [InlineData(0.5f, 6f)]
    [InlineData(1.5f, 6f)]
    [InlineData(2.35f, 6f)]
    [InlineData(-3f, 30f)]
    public async Task TheLevelOfDetailInTheShadowMapDoesNotShadeTheOneOnScreen(float offsetInTexels, float eyeHeight)
    {
        await using var stage = await SunlitAsync(ForwardPlusRenderer.PathId, ToSun, ("shadowDistance", 40f), ("shadowCascades", 1u));
        const float texel = 0.0362f;
        // From near by the detailed square is on screen, from high up the simplified one.
        stage.Place(Simplified(offsetInTexels * texel, offsetInTexels > 0f ? 15f : 0.1f), new(0f, 0f, -6f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.LookFrom(new(0f, eyeHeight, -5f), new(0f, 0f, -6f));
        var image = await stage.ShootAsync();
        foreach (var at in new Vector3[] { new(0f, 0f, -6f), new(-1.3f, 0f, -5f), new(1.7f, 0f, -8f) })
            Assert.True(Pixel(image, stage.At(at)).X > 140f, $"{offsetInTexels} texels: the square is {Pixel(image, stage.At(at))} at {at}.");
    }
}
