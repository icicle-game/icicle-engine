using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Render.Features;
using Icicle.Render.Fog;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Shaders;

namespace Icicle.Render.OpaqueGeometry;

public sealed record ViewMatrices(
    float[] ViewFromWorld,
    float[] ClipFromWorld,
    float[] CameraPlanes,
    SunCascades Sun);

/// <summary>The per-view uniform block and <c>icicle_view</c> WESL library.</summary>
public static class ViewUniform
{
    private const int SunAt = 80;
    private const int PagesAt = SunAt + SunCascades.Words;
    private const int FogAt = PagesAt + SunPages.Words;
    private const int AirAt = FogAt + FogUniform.Words;
    public const int Words = AirAt + 4 + 4 * MovingAir.MostPushers;
    public const int Bytes = Words * 4;

    public static readonly ShaderLibrary Library = new(
        "icicle_view",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = FogUniform.Wesl + SoftShadows.Wesl + SunCascades.Wesl + SunPages.Wesl + $$"""
struct View {
  clip_from_world: mat4x4f,
  view_from_world: mat4x4f,
  // Of the first square of the sun's shadow, or of its pages; in a draw into a shadow map, of what it draws.
  light_clip_from_world: mat4x4f,
  camera: vec4f,
  sun_direction: vec4f,
  sun_color: vec4f,
  sky: vec4f,
  ground: vec4f,
  mode: vec4u,
  frame: vec4f,
  env: vec4f,
  shadow: SunShadow,
  pages: SunPages,
  fog: Fog,
  // The wind along X and Z in meters per second, from 0 to 1 how much it comes in gusts, and how many of the next there are.
  air: vec4f,
  // Those who push plants aside: where they stand, and how many meters around.
  pushers: array<vec4f, {{MovingAir.MostPushers}}>,
}

// The fog in front of a premultiplied color, which hides that much of each color of what is behind it. Additive light has nothing behind it to take the light of the fog, so it fades to black.
fn in_fog(view: View, in_volume: vec4f, rgb: vec3f, hides: vec3f, world: vec3f, additive: bool) -> vec3f {
  if (!has_fog(view.fog)) { return rgb; }
  let ray = fog_ray(view.fog, view.camera.y, world - view.camera.xyz);
  let fog = fog_before(view.fog, in_volume, ray, view.sun_direction.xyz, view.sun_color.rgb);
  return rgb * (1.0 - fog.a) + select(fog.rgb * hides, vec3f(0.0), additive);
}

// What the View's froxels hold in front of a point: the `in_volume` of `in_fog`.
fn fog_volume_before(view: View, volume: texture_2d_array<f32>, smp: sampler, world: vec3f) -> vec4f {
  if (view.fog.volume_range == 0.0) { return vec4f(0.0); }
  let clip = view.clip_from_world * vec4f(world, 1.0);
  let uv = clip.xy / max(clip.w, 1e-4) * vec2f(0.5, -0.5) + 0.5;
  return fog_in_volume(view.fog, volume, smp, uv, fog_ray(view.fog, view.camera.y, world - view.camera.xyz).dist);
}
""",
        });

    public static ViewMatrices ComputeMatrices(CameraView view, float[] sunDirection, SunShadowSettings shadow, int shadowMapSize)
    {
        var viewFromWorld = ViewMath.Invert(ViewMath.FromAffine(view.Transform));
        var unjittered = ViewMath.Multiply(view.Projection, viewFromWorld);
        var clipFromWorld = view.JitteredProjection is not null
            ? ViewMath.Multiply(view.JitteredProjection, viewFromWorld)
            : unjittered;
        return new ViewMatrices(
            viewFromWorld,
            clipFromWorld,
            ViewMath.FrustumPlanes(unjittered),
            SunCascades.Fit(view.Transform, view.Projection, new(sunDirection), shadow, shadowMapSize));
    }

    public static byte[] Pack(
        CameraView view,
        ViewMatrices matrices,
        Lighting lighting,
        ViewMode mode,
        float time,
        bool skipShadow = false,
        uint envTextureHandle = 0u,
        float envMaxMip = 0f,
        float envIntensity = 0f,
        float envRotCos = 1f,
        float envRotSin = 0f,
        PostProcessSettings? postProcess = null,
        float fogVolumeRange = 0f,
        SunPages? pages = null,
        MovingAir? air = null)
    {
        var bytes = new byte[Bytes];
        var f32 = MemoryMarshal.Cast<byte, float>(bytes);
        var u32 = MemoryMarshal.Cast<byte, uint>(bytes);

        matrices.ClipFromWorld.CopyTo(f32);                  // 0..15
        matrices.ViewFromWorld.CopyTo(f32.Slice(16));        // 16..31
        (pages?.ClipFromWorld ?? matrices.Sun.All[0].ClipFromWorld).CopyTo(f32.Slice(32)); // 32..47

        f32[48] = view.Transform[3];
        f32[49] = view.Transform[7];
        f32[50] = view.Transform[11];
        f32[51] = 1f;

        f32[52] = lighting.SunDirection[0];
        f32[53] = lighting.SunDirection[1];
        f32[54] = lighting.SunDirection[2];

        f32[56] = lighting.SunColor[0];
        f32[57] = lighting.SunColor[1];
        f32[58] = lighting.SunColor[2];

        f32[60] = lighting.Sky[0];
        f32[61] = lighting.Sky[1];
        f32[62] = lighting.Sky[2];

        f32[64] = lighting.Ground[0];
        f32[65] = lighting.Ground[1];
        f32[66] = lighting.Ground[2];

        u32[68] = (uint)mode;
        u32[69] = envTextureHandle;
        u32[70] = ScreenReflections.IsOn(view, postProcess, mode) ? 1u : 0u;

        f32[72] = time;
        f32[73] = (float)view.Viewport.Width / Math.Max(1, view.Viewport.Height);
        f32[74] = view.Upscaling?.RenderScale ?? 1f;

        f32[76] = envMaxMip;
        f32[77] = envIntensity;
        f32[78] = envRotCos;
        f32[79] = envRotSin;

        matrices.Sun.Pack(f32[SunAt..], cast: !skipShadow, pages?.Depth);
        pages?.Pack(f32[PagesAt..]);
        MemoryMarshal.Write(MemoryMarshal.AsBytes(f32[FogAt..]), FogUniform.Of(view, postProcess, fogVolumeRange));
        PackAir(f32, air);

        return bytes;
    }

    private static void PackAir(Span<float> into, MovingAir? air)
    {
        if (air is null) return;
        var count = Math.Min(air.Pushers.Count, MovingAir.MostPushers);
        new Vector4(air.Wind, air.Gusts, count).CopyTo(into[AirAt..]);
        for (var i = 0; i < count; i++) air.Pushers[i].CopyTo(into[(AirAt + 4 + 4 * i)..]);
    }

    /// <summary>The View a light draws one square of its shadow with: the square's clip matrix, the light as the eye.</summary>
    internal static void PackShadow(Span<float> into, ReadOnlySpan<float> clipFromWorld, Vector3 light, float time, MovingAir? air)
    {
        into.Clear();
        clipFromWorld.CopyTo(into.Slice(32, 16));
        light.CopyTo(into.Slice(48, 3));
        into[51] = 1f;
        into[72] = time;
        into[73] = 1f;
        into[74] = 1f;
        PackAir(into, air);
    }
}
