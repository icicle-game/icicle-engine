using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Render.Deferred;

namespace Icicle.Render.Tests;

/// <summary>What `icicle.pbr` adds to a plain surface: a clear coat, sheen, stretched reflections and how strongly it reflects.</summary>
public sealed class SurfaceLayersGpuTests
{
    private static readonly (string, object?)[] Plain = [("aoIntensity", 0f)];
    private static readonly Vector3 White = Vector3.One;

    /// <summary>A plane of that material at the origin, 60 cm a side, whose picture is taken from 4 m away.</summary>
    private static async Task<ScreenSpaceStage> StageAsync(
        string path, Vector3 sky, float sun, Vector3 color, float metallic, float roughness, params (string Name, JsonNode? Value)[] more)
    {
        var stage = await ScreenSpaceStage.SunlitAsync(path, Vector3.UnitY, ("intensity", sun), ("castShadows", 0u));
        stage.LightEvenly(sky);
        stage.Place(BakedMesh.FromMeshData(Primitives.CreatePlane(6f, 6f)), Vector3.Zero, Quaternion.Identity, BuiltInShadingModels.Pbr, color, metallic, roughness, more: more);
        return stage;
    }

    /// <summary>The light that comes from the origin towards an eye at that cosine to the plane.</summary>
    private static async Task<Vector3> SeenAsync(ScreenSpaceStage stage, float cosine)
    {
        stage.LookFrom(4f * new Vector3(0f, cosine, MathF.Sqrt(1f - cosine * cosine) + 1e-4f), Vector3.Zero);
        return Linear(ScreenSpaceStage.Pixel(await stage.ShootAsync(Plain), stage.At(Vector3.Zero)));
    }

    private static Vector3 Linear(Vector3 pixel)
    {
        static float Of(float c) => c <= 0.04045f * 255f ? c / 255f / 12.92f : MathF.Pow((c / 255f + 0.055f) / 1.055f, 2.4f);
        return new(Of(pixel.X), Of(pixel.Y), Of(pixel.Z));
    }

    private static void Near(Vector3 expected, Vector3 seen, float tolerance, string what) =>
        Assert.True((expected - seen).Length() <= tolerance, $"{what}: {seen} instead of {expected}.");

    private static JsonNode Rgb(float r, float g, float b) => new JsonArray(r, g, b);

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task ASurfaceReflectsAsStronglyAsItsIndexOfRefractionSays(string path)
    {
        async Task Reflects(Vector3 straight, string what, params (string, JsonNode?)[] more)
        {
            await using var stage = await StageAsync(path, White, 0f, Vector3.Zero, 0f, 0f, more);
            Near(straight, await SeenAsync(stage, 1f), 0.012f, what);
        }
        await Reflects(new(0.04f), "glass");
        await Reflects(new(0.111f), "sapphire", ("ior", 2f));
        await Reflects(new(0.172f), "diamond", ("ior", 2.42f));
        await Reflects(new(0.04f, 0f, 0f), "a red reflection", ("specularColorFactor", Rgb(1f, 0f, 0f)));
        await Reflects(new(0.02f), "half a reflection", ("specularFactor", 0.5f));

        await using var dull = await StageAsync(path, White, 0f, Vector3.Zero, 0f, 0f, ("specularFactor", 0f));
        Near(Vector3.Zero, await SeenAsync(dull, 0.1f), 0.001f, "no reflection, seen from the side");
        // A metal reflects its own color whatever the rest says.
        await using var metal = await StageAsync(path, White, 0f, new(0.8f), 1f, 0f, ("specularFactor", 0f), ("ior", 1f));
        Near(new(0.8f), await SeenAsync(metal, 1f), 0.02f, "a metal");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task ACoatKeepsWhatItReflectsFromTheSurfaceUnderIt(string path)
    {
        await using var stage = await StageAsync(path, Vector3.Zero, 0f, Vector3.Zero, 0f, 1f, ("emissiveFactor", Rgb(1f, 1f, 1f)), ("clearcoatFactor", 1f));
        Near(new(0.96f), await SeenAsync(stage, 1f), 0.015f, "seen straight on");
        Near(new(0.59f), await SeenAsync(stage, 0.1736f), 0.015f, "seen from 80 degrees");

        // With white light from all sides it is as bright as without a coat.
        await using var even = await StageAsync(path, White, 0f, White, 0f, 1f, ("specularFactor", 0f), ("clearcoatFactor", 1f));
        foreach (var cosine in (float[])[1f, 0.5f, 0.2f]) Near(White, await SeenAsync(even, cosine), 0.03f, $"coated white at {cosine}");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task ACoatLiesFlatOverABumpySurface(string path)
    {
        async Task<float> SunSpot(bool tangents, params (string, JsonNode?)[] more)
        {
            await using var stage = await StageAsync(path, Vector3.Zero, 0.2f, White, 1f, 0.2f);
            var plane = Primitives.CreatePlane(6f, 6f);
            for (var i = 0; i < plane.Normals.Length; i++) if (!tangents && i % 7 >= 3) plane.Normals[i] = 0f;
            // The normal of the whole plane leans 30 degrees to one side.
            stage.App.Assets.Create("icicle.texture:lean", new BakedTexture
            {
                ColorSpace = TextureColorSpace.Linear, Usage = TextureUsage.Wrap, Sampler = SamplerKind.LinearRepeat,
                SourceSize = (1, 1), Width = 1, Height = 1, Levels = [[191, 128, 238, 255]],
            });
            stage.Place(
                BakedMesh.FromMeshData(plane), new(0f, 0.01f, 0f), Quaternion.Identity, BuiltInShadingModels.Pbr, White, 1f, 0.2f, "bumpy",
                more: [("normalTexture", "icicle.texture:lean"), .. more]);
            return (await SeenAsync(stage, 1f)).X;
        }
        Assert.True(await SunSpot(true) < 0.05f, "The bumpy metal mirrors the sun straight up.");
        Assert.True(await SunSpot(true, ("clearcoatFactor", 1f), ("clearcoatRoughnessFactor", 0.2f)) > 0.3f, "The coat does not mirror the sun straight up.");
        Assert.True(
            await SunSpot(true, ("clearcoatFactor", 1f), ("clearcoatRoughnessFactor", 0.2f), ("clearcoatNormalTexture", "icicle.texture:lean")) < 0.05f,
            "The coat does not follow its own normal map.");
        Assert.True(await SunSpot(false) > 0.3f, "A mesh without tangents does not show its plain normal.");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task ASmoothCoatOnARoughFloorMirrorsWhatStandsOnIt(string path)
    {
        async Task<Vector3> Reflection(float coat)
        {
            await using var stage = await ScreenSpaceStage.CreateAsync(path, (0f, 0f, 1f), (new(6f, 3f), new(1f, 0f, 0f)));
            stage.Place(
                BakedMesh.FromMeshData(Primitives.CreatePlane(20f, 20f)), new(0f, 0.002f, 0f), Quaternion.Identity, BuiltInShadingModels.Pbr, Vector3.Zero, 0f, 1f,
                "coated", more: [("clearcoatFactor", coat)]);
            return ScreenSpaceStage.Pixel(await stage.ShootAsync(("aoIntensity", 0f), ("ssrEnabled", 1u)), ScreenSpaceStage.PixelOf(new(0f, 0.002f, -3f)));
        }
        Assert.True((await Reflection(0f)).X < 20f);
        Assert.True((await Reflection(1f)).X > 60f);
    }

    /// <summary>The share of an even light that a cloth throws back, summed over the hemisphere.</summary>
    private static float SheenOf(float cosine, float roughness)
    {
        var (alpha, v, sum) = ((double)roughness * roughness, new Vector3(MathF.Sqrt(1f - cosine * cosine), 0f, cosine), 0.0);
        const int steps = 400;
        for (var i = 0; i < steps; i++)
        {
            for (var j = 0; j < steps; j++)
            {
                var (z, turn) = ((i + 0.5f) / steps, 2f * MathF.PI * (j + 0.5f) / steps);
                var across = MathF.Sqrt(1f - z * z);
                Vector3 l = new(across * MathF.Cos(turn), across * MathF.Sin(turn), z);
                var h = Vector3.Normalize(l + v);
                var d = (2.0 + 1.0 / alpha) * Math.Pow(Math.Max(1.0 - h.Z * h.Z, 1e-7), 0.5 / alpha) / (2.0 * Math.PI);
                sum += d / (4.0 * (z + cosine - z * cosine)) * z;
            }
        }
        return (float)(sum * 2.0 * Math.PI / (steps * steps));
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task ClothShinesMostSeenFromTheSideAndAddsNoLight(string path)
    {
        foreach (var roughness in (float[])[0.3f, 0.6f, 1f])
        {
            await using var velvet = await StageAsync(
                path, White, 0f, Vector3.Zero, 0f, 1f, ("specularFactor", 0f), ("sheenColorFactor", Rgb(1f, 1f, 1f)), ("sheenRoughnessFactor", roughness));
            await using var white = await StageAsync(
                path, White, 0f, White, 0f, 1f, ("specularFactor", 0f), ("sheenColorFactor", Rgb(1f, 1f, 1f)), ("sheenRoughnessFactor", roughness));
            foreach (var cosine in (float[])[0.95f, 0.3f])
            {
                Near(new(SheenOf(cosine, roughness)), await SeenAsync(velvet, cosine), 0.08f, $"sheen of roughness {roughness} at {cosine}");
                Near(White, await SeenAsync(white, cosine), 0.02f, $"white cloth of roughness {roughness} at {cosine}");
            }
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task TheSunStretchesAlongTheTangentOfBrushedMetal(string path)
    {
        async Task<(float AlongX, float AlongZ)> Spot(bool tangents, params (string, JsonNode?)[] more)
        {
            await using var stage = await ScreenSpaceStage.SunlitAsync(path, Vector3.UnitY, ("intensity", 0.05f), ("castShadows", 0u));
            stage.LightEvenly(Vector3.Zero);
            var plane = Primitives.CreatePlane(6f, 6f);
            if (!tangents) plane = plane with { Normals = [.. plane.Normals.Select(static (n, i) => i % 7 < 3 ? n : 0f)] };
            stage.Place(BakedMesh.FromMeshData(plane), Vector3.Zero, Quaternion.Identity, BuiltInShadingModels.Pbr, White, 1f, 0.3f, more: more);
            stage.LookFrom(new(0f, 4f, 0.001f), Vector3.Zero);
            var image = await stage.ShootAsync(Plain);
            return (Linear(ScreenSpaceStage.Pixel(image, stage.At(new(0.8f, 0f, 0f)))).X, Linear(ScreenSpaceStage.Pixel(image, stage.At(new(0f, 0f, 0.8f)))).X);
        }
        var (x, z) = await Spot(tangents: true);
        Assert.InRange(x / z, 0.9f, 1.1f);
        (x, z) = await Spot(tangents: true, ("anisotropyStrength", 0.8f));
        Assert.True(x > 2f * z, $"{x} along the tangent, {z} across it.");
        (x, z) = await Spot(tangents: true, ("anisotropyStrength", 0.8f), ("anisotropyRotation", MathF.PI / 2f));
        Assert.True(z > 2f * x, $"{x} across the turned tangent, {z} along it.");
        // Without a tangent there is no direction to stretch it in.
        (x, z) = await Spot(tangents: false, ("anisotropyStrength", 0.8f));
        Assert.True(x > 0f);
        Assert.InRange(x / z, 0.9f, 1.1f);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task AllLayersGoTogetherOnEveryKindOfSurface(string path)
    {
        (string, JsonNode?)[] all =
        [
            ("clearcoatFactor", 1f), ("sheenColorFactor", Rgb(0.2f, 0.1f, 0f)), ("sheenRoughnessFactor", 0.5f), ("anisotropyStrength", 0.5f), ("ior", 1.8f),
        ];
        await using var stage = await StageAsync(path, new(0.5f), 1f, new(0.3f), 0.2f, 0.4f, all);
        var sphere = BakedMesh.FromMeshData(Primitives.CreateSphere(0.5f));
        stage.Place(sphere, new(-0.7f, 0.5f, 0f), Quaternion.Identity, BuiltInShadingModels.Pbr, new(0.3f), 0f, 0.4f, "masked", new() { AlphaMode = AlphaMode.Mask }, all);
        stage.Place(sphere, new(0.7f, 0.5f, 0f), Quaternion.Identity, BuiltInShadingModels.Pbr, new(0.3f), 0f, 0.4f, "blended", new() { AlphaMode = AlphaMode.Blend }, all);
        stage.LookFrom(new(0f, 2f, 3f), Vector3.Zero);
        var image = await stage.ShootAsync(Plain);
        foreach (var x in (float[])[-0.7f, 0f, 0.7f])
            Assert.InRange(ScreenSpaceStage.Pixel(image, stage.At(new(x, x == 0f ? 0f : 0.5f, 0f))).X, 40f, 250f);
    }

    /// <summary>The model of a game that says what the surface is and leaves the rest to <c>icicle::pbr</c>.</summary>
    private static readonly ShadingModelDefinition Borrowed = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "test.borrowed",
        Shader = new(new("test_borrowed", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./borrowed.wesl"] = """
import test_borrowed_params::Params;
import icicle::pbr::plain_surface;
import icicle::shading::{SurfaceInput, LightSample};
alias Surface = icicle::pbr::Surface;

fn surface(p: Params, i: SurfaceInput) -> Surface {
  var s = plain_surface(p.base_color_factor.rgb, normalize(i.normal), 0.0, 0.5);
  s.alpha = p.base_color_factor.a;
  return s;
}
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return icicle::pbr::direct(s, l, v); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return icicle::pbr::indirect(s, v); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return icicle::pbr::resolve(s, lit, v); }
""",
        }), "test_borrowed::borrowed"),
        Schema = [new("baseColorFactor", MaterialSchema.Param(FieldSchema.Vec4f, new ParamOptions { Default = MaterialSchema.Vec(1, 1, 1, 1) }))],
    });

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task AModelThatTakesItsLightFromPbrBlendsAsPbrDoes(string path)
    {
        async Task<Vector3> PaneAsync(ShadingModelDefinition model, float alpha)
        {
            await using var stage = await ScreenSpaceStage.SunlitAsync(
                path, Vector3.UnitY, [new PluginDefinition("test.borrowed", register: [Borrowed])], ("intensity", 2f), ("castShadows", 0u));
            stage.LightEvenly(new(0.1f, 0.2f, 0.3f));
            stage.Place(BakedMesh.FromMeshData(Primitives.CreatePlane(6f, 6f)), Vector3.Zero, Quaternion.Identity, model, White, 0f, 0.5f,
                state: new() { AlphaMode = AlphaMode.Blend }, more: ("baseColorFactor", new JsonArray(0.6f, 0.3f, 0.1f, alpha)));
            return await SeenAsync(stage, 0.7f);
        }
        foreach (var alpha in (float[])[0f, 0.3f, 1f])
            Near(await PaneAsync(BuiltInShadingModels.Pbr, alpha), await PaneAsync(Borrowed, alpha), 0.006f, $"alpha {alpha}");
    }
}
