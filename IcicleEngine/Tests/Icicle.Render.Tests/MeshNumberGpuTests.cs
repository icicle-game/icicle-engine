using System.Numerics;
using Icicle.Core;
using Icicle.Render.Deferred;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using static Icicle.Render.Tests.ScreenSpaceStage;

namespace Icicle.Render.Tests;

/// <summary>Objects that share a Material are told apart by the number each of them has.</summary>
[Collection("RenderLlvmpipeGpu")]
public sealed class MeshNumberGpuTests
{
    /// <summary>Glows redder the larger the lower byte of the number is, and greener the larger the upper one is.</summary>
    private static readonly ShadingModelDefinition Numbered = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "test.numbered",
        Shader = new(new("test_numbered", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./numbered.wesl"] = """
import test_numbered_params::Params;
import icicle::shading::{SurfaceInput, LightSample};

struct Surface { color: vec3f }

fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(vec3f(f32(i.number & 255u), f32(i.number >> 8u), 0.0) / 255.0); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return s.color; }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit, 1.0); }
""",
        }), "test_numbered::numbered"),
        Schema = [new("baseColorFactor", MaterialSchema.Param(FieldSchema.Vec4f, new ParamOptions { Default = MaterialSchema.Vec(1, 1, 1, 1) }))],
    });

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task AShadingModelReadsTheNumberOfEachObject(string path)
    {
        await using var stage = await SunlitAsync(path, new(0f, 1f, 0f), [new PluginDefinition("test.numbered", register: [Numbered])]);
        var world = stage.App.World;
        Vector3[] places = [new(-1.5f, 1f, -4f), new(0f, 1f, -4f), new(1.5f, 1f, -4f)];
        var boxes = places.Select((at, i) => stage.Box($"box{i}", at, new(0.4f), Numbered, Vector3.One)).ToArray();
        void Number(int box, uint number, bool decals = true) =>
            world.Set(boxes[box], world.Get<MeshRenderer>(boxes[box]) with { Number = number, ReceivesDecals = decals });
        async Task<string[]> SeenAsync()
        {
            var image = await stage.ShootAsync(("tonemap", "none"));
            return [.. places.Select(at => Pixel(image, stage.At(at))).Select(static c => $"{(c.X > 60f ? "red" : "")}{(c.Y > 60f ? "green" : "")}")];
        }

        Number(1, 255);
        Number(2, 65535, decals: false);
        Assert.Equal(["", "red", "redgreen"], await SeenAsync());

        // It changes while the game runs, and the other marks of an object stay as they are.
        Number(0, 255 << 8, decals: false);
        Number(2, 0);
        Assert.Equal(["green", "red", ""], await SeenAsync());
    }
}
