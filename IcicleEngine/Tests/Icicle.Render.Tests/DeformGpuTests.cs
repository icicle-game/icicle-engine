using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Nature;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Deferred;
using Icicle.Tests;
using Icicle.WebGpu.Native;
using static Icicle.Render.Tests.ScreenSpaceStage;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class DeformGpuTests
{
    /// <summary>A matte surface with an outline whose Material pushes a mesh away and lets it grow around its origin.</summary>
    private static readonly ShadingModelDefinition Pushed = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "test.pushed",
        Shader = new(new("test_pushed", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./pushed.wesl"] = """
import test_pushed_params::Params;
import icicle::shading::{SurfaceInput, LightSample, VertexInput, OutlineExtent, outline_world};
import icicle::gi::irradiance;
import icicle::frame::time;

struct Surface { color: vec4f, n: vec3f }

fn deform(p: Params, i: VertexInput) -> vec3f { return p.push + (i.position - i.origin) * p.grow + vec3f(0.0, p.rise * time(), 0.0); }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(p.base_color_factor, normalize(i.normal)); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return s.color.rgb * l.color * l.shadow * saturate(dot(s.n, l.direction)) * 0.3; }
fn indirect(s: Surface, v: vec3f) -> vec3f { return s.color.rgb * irradiance(s.n); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit, s.color.a); }
fn coverage(p: Params, i: SurfaceInput) -> f32 { return p.base_color_factor.a; }
fn outline_extent(p: Params, i: VertexInput) -> OutlineExtent { return OutlineExtent(0.04, outline_world); }
fn outline_color(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(1.0, 0.0, 0.0, 1.0); }
""",
        }), "test_pushed::pushed"),
        Schema =
        [
            new("baseColorFactor", MaterialSchema.Param(FieldSchema.Vec4f, new ParamOptions { Default = MaterialSchema.Vec(1, 1, 1, 1) })),
            new("push", MaterialSchema.Param(FieldSchema.Vec3f, new ParamOptions { Default = MaterialSchema.Vec(0, 0, 0) })),
            new("grow", MaterialSchema.Param(FieldSchema.Vec3f, new ParamOptions { Default = MaterialSchema.Vec(0, 0, 0) })),
            new("rise", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.0) })),
        ],
        Functions = ["coverage", "deform", "outline_extent", "outline_color"],
        OutlineReach = static _ => new(0.04f, 0f),
        DeformReach = static p =>
        {
            static float Number(JsonNode? v) => Convert.ToSingle(v!.GetValue<object>(), CultureInfo.InvariantCulture);
            float Length(string name) => new Vector3(Number(p[name]![0]), Number(p[name]![1]), Number(p[name]![2])).Length();
            // No vertex is farther than a meter from its origin here.
            return Length("push") + Length("grow") + Number(p["rise"]);
        },
    });

    /// <summary>A surface that glows green up to 4 m from the camera and red from there on, and bluer the more of the world a pixel covers.</summary>
    private static readonly ShadingModelDefinition Near = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "test.near",
        Shader = new(new("test_near", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./near.wesl"] = """
import test_near_params::Params;
import icicle::shading::{SurfaceInput, LightSample, eye};

struct Surface { color: vec3f }

fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(select(vec3f(1.0, 0.0, 0.0), p.base_color_factor.rgb, distance(eye(), i.position) < 4.0) + vec3f(0.0, 0.0, 8.0 * length(i.position_ddx))); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return s.color; }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit, 1.0); }
""",
        }), "test_near::near"),
        Schema = [new("baseColorFactor", MaterialSchema.Param(FieldSchema.Vec4f, new ParamOptions { Default = MaterialSchema.Vec(1, 1, 1, 1) }))],
    });

    private static readonly PluginDefinition Plugin = new("test.pushed", register: [Pushed, Near]);

    private static async Task<ScreenSpaceStage> FloorAsync(string path, bool lamp = false, bool pages = false)
    {
        var stage = await SunlitAsync(path, new(-1f, 1f, 0.5f), [Plugin], ("intensity", lamp ? 0f : 2f), ("virtualShadows", pages ? 1u : 0u));
        stage.Box("floor", new(0f, -0.1f, 0f), new(6f, 0.1f, 6f), BuiltInShadingModels.Pbr, new(0.8f));
        if (lamp)
        {
            stage.App.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -2f, 3f, 1f })),
                LightingComponents.PointLight.Init(("intensity", 20f), ("range", 12f), ("castShadows", 1u)));
        }
        stage.LookFrom(new(0f, 2f, 4f), new(0f, 0.5f, 0f));
        return stage;
    }

    private static readonly Vector3 There = new(0f, 0.8f, 0f);

    /// <summary>A ball with a radius of 0.75 m at <see cref="There"/>: put there and scaled by its Transform, or by its Material from behind the eye, where its front would face away.</summary>
    private static Entity Ball(ScreenSpaceStage stage, bool pushed, RenderState? state = null)
    {
        var from = pushed ? There + new Vector3(5f, 4f, 30f) : There;
        var ball = stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateSphere(0.5f, 48, 32)), from, Quaternion.Identity, Pushed, new(0.2f, 0.9f, 0.4f), name: "ball", state: state,
            more: [("baseColorFactor", new JsonArray(0.2f, 0.9f, 0.4f, state is null ? 1f : 0.5f)), ("push", pushed ? new JsonArray(-5f, -4f, -30f) : new JsonArray(0f, 0f, 0f)), ("grow", pushed ? new JsonArray(0.5f, 0.5f, 0.5f) : new JsonArray(0f, 0f, 0f))]);
        if (!pushed) stage.App.World.Insert(ball, CoreComponents.Transform.Init(("translation", new[] { from.X, from.Y, from.Z }), ("scale", new[] { 1.5f, 1.5f, 1.5f })));
        return ball;
    }

    private static void AssertSamePicture(RgbaImage expected, RgbaImage actual)
    {
        var off = 0;
        for (var i = 0; i < expected.Pixels.Length; i += 4)
        {
            // Rounding may give a pixel on an edge to the other side.
            if (Math.Abs(expected.Pixels[i] - actual.Pixels[i]) + Math.Abs(expected.Pixels[i + 1] - actual.Pixels[i + 1]) + Math.Abs(expected.Pixels[i + 2] - actual.Pixels[i + 2]) > 12) off++;
        }
        Assert.True(off < 40, $"{off} pixels differ.");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, "sun")]
    [InlineData(ForwardPlusRenderer.PathId, "lamp")]
    [InlineData(ForwardPlusRenderer.PathId, "blended")]
    [InlineData(ForwardPlusRenderer.PathId, "wireframe")]
    [InlineData(DeferredRenderer.PathId, "sun")]
    [InlineData(DeferredRenderer.PathId, "lamp")]
    [InlineData(DeferredRenderer.PathId, "blended")]
    [InlineData(DeferredRenderer.PathId, "wireframe")]
    public async Task AMeshThatItsMaterialMovesLooksAsIfItStoodThere(string path, string how)
    {
        async Task<(RgbaImage Image, string? Middle, string Ball)> Seen(bool pushed)
        {
            await using var stage = await FloorAsync(path, lamp: how == "lamp");
            if (how == "wireframe") await stage.ShowAsync(ViewMode.LitWireframe);
            var ball = Ball(stage, pushed, how == "blended" ? new RenderState { AlphaMode = AlphaMode.Blend } : null);
            return (await stage.ShootAsync(), await stage.PickAsync(stage.At(There)), ValueCodec.EncodeEntityId(ball).ToJsonString());
        }
        var expected = await Seen(pushed: false);
        var actual = await Seen(pushed: true);
        // The ball is in the picture, and so is its shadow to the right of it.
        var (x, y) = PixelOfThere();
        Assert.True(Pixel(expected.Image, (x, y)).Y > Pixel(expected.Image, (x, y)).X + 20f, $"{Pixel(expected.Image, (x, y))}");
        AssertSamePicture(expected.Image, actual.Image);
        if (how != "blended") Assert.Equal((expected.Ball, actual.Ball), (expected.Middle, actual.Middle));

        static (int, int) PixelOfThere() => (Size / 2, Size / 2 - 10);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task AnyShadingModelKnowsWhereTheCameraIsAndHowMuchAPixelCovers(string path)
    {
        await using var stage = await FloorAsync(path);
        stage.Box("slab", new(0f, 0.3f, 0f), new(6f, 0.1f, 12f), Near, new(0f, 1f, 0f));
        stage.LookFrom(new(0f, 2f, 0f), new(0f, 0.4f, -4f));
        var image = await stage.ShootAsync();
        var (close, far) = (Pixel(image, stage.At(new(0f, 0.4f, -2f))), Pixel(image, stage.At(new(0f, 0.4f, -6f))));
        Assert.True(close.Y > 200f && close.X < 20f && far.X > 200f && far.Y < 20f, $"{close} {far}");
        foreach (var at in new[] { new Vector3(0f, 0.4f, -2f), new Vector3(0f, 0.4f, -6f) })
        {
            // How deep in the picture it lies, along the way the camera looks.
            var deep = Vector3.Dot(at - new Vector3(0f, 2f, 0f), Vector3.Normalize(new(0f, -1.6f, -4f)));
            var covered = 8.0 * 2.0 * Math.Tan(Math.PI / 6) * deep / Size;
            Assert.Equal(255.0 * (1.055 * Math.Pow(covered, 1 / 2.4) - 0.055), Pixel(image, stage.At(at)).Z, 6.0);
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task ATileThatItsMaterialTurnsToTheEyeIsDrawn(string path)
    {
        await using var stage = await FloorAsync(path);
        stage.LightEvenly(Vector3.One);
        stage.LookFrom(new(0f, 5f, 0.1f), new(0f, 0f, 0f));
        // It faces down, as its cluster says, and mirrored along one side it faces up.
        var tile = BakedMesh.FromMeshData(Primitives.CreateQuad(1f, 1f));
        (tile.ClusterBounds[6], tile.ClusterBounds[7]) = (1f, 0f);
        stage.Place(
            tile, There, Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2f), Pushed, new(0f, 1f, 0f), name: "tile",
            more: [("grow", new JsonArray(-2f, 0f, 0f))]);
        var seen = Pixel(await stage.ShootAsync(), stage.At(There));
        Assert.True(seen.Y > 50f && seen.X < 20f, $"{seen}");
    }

    [Fact]
    public async Task TheShadowPagesOfAMeshThatItsMaterialMovesAreDrawnOnce()
    {
        await using var stage = await FloorAsync(DeferredRenderer.PathId, pages: true);
        stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateSphere(0.5f, 48, 32)), There, Quaternion.Identity, Pushed, new(0.2f, 0.9f, 0.4f), name: "ball", more: [("rise", 1f)]);
        await stage.ShootAsync();
        for (var i = 0; i < 3; i++)
        {
            stage.App.Step(1.0 / 60.0);
            var (wanted, drawn, missing) = await stage.ShadowPagesAsync();
            Assert.True(wanted > 0u);
            Assert.Equal((0u, 0u), (drawn, missing));
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task WhatIsLeftOfEarlierPicturesIsNotTrustedWhereAMaterialMovesAMesh(string path)
    {
        await using var stage = await FloorAsync(path);
        Ball(stage, pushed: true);
        await stage.ShowAsync(ViewMode.ReactiveMask);
        var mask = await stage.ShootAsync();
        Assert.True(Pixel(mask, stage.At(There)).X > 250f);
        Assert.True(Pixel(mask, stage.At(new(-2f, 0f, 0f))).X < 5f);
    }

    /// <summary>The code of all shaders that draw one thing of each kind of Material on a Render Path.</summary>
    private static async Task<HashSet<string>> ShadersAsync(string path, params PluginRef[] plugins)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, DeferredPlugin.Plugin, .. plugins], Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
        var world = app.World;
        world.Spawn(CoreComponents.Transform.Init(("rotation", new[] { -0.5f, 0f, 0f, 0.866f })), LightingComponents.DirectionalLight.Init(("virtualShadows", path == DeferredRenderer.PathId ? 1u : 0u)));
        world.Spawn(CoreComponents.Transform.Init(("translation", new[] { 0f, 2f, 0f })), LightingComponents.PointLight.Init(("castShadows", 1u)));
        world.Spawn(CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })), CameraComponents.Projection.Init(("kind", "perspective")), CameraComponents.Camera.Init(("path", path)));
        var mesh = app.Assets.Create("icicle.mesh:box", BakedMesh.FromMeshData(Primitives.CreateBox()));
        var n = 0;
        void Add(ShadingModelDefinition model, AlphaMode mode, params (string Name, JsonNode? Value)[] parameters) => world.Spawn(
            CoreComponents.Transform.Init(),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", app.Assets.Create(
                $"icicle.material:m{n++}", MaterialData.Create(model, parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal), new RenderState { AlphaMode = mode })))));
        foreach (var mode in (AlphaMode[])[AlphaMode.Opaque, AlphaMode.Mask, AlphaMode.Blend])
        {
            Add(BuiltInShadingModels.Pbr, mode);
            Add(BuiltInShadingModels.Unlit, mode);
            Add(BuiltInShadingModels.Toon, mode, ("outlineWidthMode", "worldCoordinates"), ("outlineWidthFactor", 0.01));
        }
        Add(BuiltInShadingModels.Pbr, AlphaMode.Opaque, ("clearcoatFactor", 1.0), ("ior", 1.4), ("anisotropyStrength", 0.5));
        Add(BuiltInShadingModels.Pbr, AlphaMode.Blend, ("transmissionFactor", 1.0));
        if (plugins.Contains(Plugin)) Add(Pushed, AlphaMode.Opaque, ("push", new JsonArray(1f, 0f, 0f)));
        foreach (var mode in (string[])["litWireframe", "reactiveMask", "lit"])
        {
            await CallRpcAsync(app, "render.set_view_mode", new JsonObject { ["mode"] = mode });
            for (var i = 0; i < 3; i++)
            {
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.ready");
            }
        }
        return [.. host.CurrentDevice!.Shaders];
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task NothingOfItIsInTheShadersOfAGameWhoseMaterialsMoveNothing(string path)
    {
        var without = await ShadersAsync(path);
        string[] added = ["moved(", "moved_triangle_at", "move_corners", "corners_of", "with_reach", "deform_reach", "origin: vec3f", "at_eye", "meters_to", "mirrored_at", "past_far", "Through"];
        Assert.All(without, code => Assert.All(added, name => Assert.DoesNotContain(name, code, StringComparison.Ordinal)));
        // Beside a material that moves its mesh, all others keep their shaders to the letter; only culling has to know of it.
        var with = await ShadersAsync(path, Plugin);
        Assert.Contains(with, static code => code.Contains("fn moved(", StringComparison.Ordinal));
        Assert.All(without.Except(with), static code => Assert.Contains("fn cull_", code, StringComparison.Ordinal));
    }
    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task AGameThatCouldHaveWaterButHasNoneCompilesNoShaderForIt(string path) =>
        Assert.All((await ShadersAsync(path, WaterPlugin.Instance)).Except(await ShadersAsync(path)), static code => Assert.Contains("fn cull_", code, StringComparison.Ordinal));
}
