using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Shaders;

namespace Icicle.Render.OpaqueGeometry;

public sealed record ViewMatrices(
    float[] ViewFromWorld,
    float[] ClipFromWorld,
    float[] CameraPlanes,
    ShadowCascade Cascade,
    float[] ShadowPlanes);

/// <summary>336-byte (84 u32 words) per-view uniform block and <c>icicle_view</c> WESL library.</summary>
public static class ViewUniform
{
    public const int Words = 84;
    public const int Bytes = Words * 4;

    public static readonly ShaderLibrary Library = new(
        "icicle_view",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = """
struct View {
  clip_from_world: mat4x4f,
  view_from_world: mat4x4f,
  light_clip_from_world: mat4x4f,
  camera: vec4f,
  sun_direction: vec4f,
  sun_color: vec4f,
  sky: vec4f,
  ground: vec4f,
  shadow: vec4f,
  mode: vec4u,
  frame: vec4f,
  env: vec4f,
}

fn cascade_shadow(
  light_clip_from_world: mat4x4f,
  shadow: vec4f,
  map: texture_depth_2d_array,
  compare: sampler_comparison,
  world: vec3f,
  n: vec3f,
) -> f32 {
  if (shadow.z > 0.5) { return 1.0; }
  let p = light_clip_from_world * vec4f(world + n * shadow.x, 1.0);
  let at = p.xy * vec2f(0.5, -0.5) + 0.5;
  if (any(at < vec2f(0.0)) || any(at > vec2f(1.0)) || p.z < 0.0 || p.z > 1.0) { return 1.0; }
  return textureSampleCompareLevel(map, compare, at, 0, p.z + shadow.y);
}

// Distance fog over a premultiplied color. Additive light has nothing behind it to take the fog color, so it fades to black.
fn distance_fog(view: View, rgb: vec3f, alpha: f32, world: vec3f, additive: bool) -> vec3f {
  let fog_mode = view.mode.z;
  if (fog_mode == 0u) { return rgb; }
  let dist = length(world - view.camera.xyz);
  var fog_factor = 0.0;
  if (fog_mode == 1u) {
    let fog_start = view.ground.w;
    let fog_end = view.shadow.w;
    fog_factor = saturate((dist - fog_start) / max(fog_end - fog_start, 1e-4));
  } else {
    let fd = dist * view.frame.w;
    fog_factor = 1.0 - exp(-(fd * fd));
  }
  if (additive) { return rgb * (1.0 - fog_factor); }
  let fog_color = vec3f(view.sun_direction.w, view.sun_color.w, view.sky.w);
  return mix(rgb, fog_color * alpha, fog_factor);
}
""",
        });

    public static ViewMatrices ComputeMatrices(CameraView view, float[] sunDirection, float distance, int shadowMapSize)
    {
        var viewFromWorld = ViewMath.Invert(ViewMath.FromAffine(view.Transform));
        var unjittered = ViewMath.Multiply(view.Projection, viewFromWorld);
        var toLight = new Vector3(sunDirection[0], sunDirection[1], sunDirection[2]);
        var cascade = ViewMath.FitCascade(unjittered, toLight, distance, distance, shadowMapSize);
        var clipFromWorld = view.JitteredProjection is not null
            ? ViewMath.Multiply(view.JitteredProjection, viewFromWorld)
            : unjittered;
        return new ViewMatrices(
            viewFromWorld,
            clipFromWorld,
            ViewMath.FrustumPlanes(unjittered),
            cascade,
            ViewMath.FrustumPlanes(cascade.ClipFromWorld));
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
        PostProcessSettings? postProcess = null)
    {
        var bytes = new byte[Bytes];
        var f32 = MemoryMarshal.Cast<byte, float>(bytes);
        var u32 = MemoryMarshal.Cast<byte, uint>(bytes);

        matrices.ClipFromWorld.CopyTo(f32);                  // 0..15
        matrices.ViewFromWorld.CopyTo(f32.Slice(16));        // 16..31
        matrices.Cascade.ClipFromWorld.CopyTo(f32.Slice(32));// 32..47

        var fogMode = postProcess?.FogMode switch
        {
            FogMode.Linear => 1u,
            FogMode.Exp2 => 2u,
            _ => 0u,
        };
        var fogColor = fogMode != 0u ? postProcess!.FogColor : null;

        f32[48] = view.Transform[3];
        f32[49] = view.Transform[7];
        f32[50] = view.Transform[11];
        f32[51] = 1f;

        f32[52] = lighting.SunDirection[0];
        f32[53] = lighting.SunDirection[1];
        f32[54] = lighting.SunDirection[2];
        f32[55] = fogColor is { Length: >= 1 } ? fogColor[0] : 0f;

        f32[56] = lighting.SunColor[0];
        f32[57] = lighting.SunColor[1];
        f32[58] = lighting.SunColor[2];
        f32[59] = fogColor is { Length: >= 2 } ? fogColor[1] : 0f;

        f32[60] = lighting.Sky[0];
        f32[61] = lighting.Sky[1];
        f32[62] = lighting.Sky[2];
        f32[63] = fogColor is { Length: >= 3 } ? fogColor[2] : 0f;

        f32[64] = lighting.Ground[0];
        f32[65] = lighting.Ground[1];
        f32[66] = lighting.Ground[2];
        f32[67] = fogMode != 0u ? postProcess!.FogStart : 0f;

        f32[68] = 1.5f * matrices.Cascade.Texel;
        f32[69] = matrices.Cascade.Texel * matrices.Cascade.DepthPerMeter;
        f32[70] = skipShadow ? 1f : 0f;
        f32[71] = fogMode != 0u ? postProcess!.FogEnd : 0f;

        u32[72] = (uint)mode;
        u32[73] = envTextureHandle;
        u32[74] = fogMode;

        f32[76] = time;
        f32[77] = (float)view.Viewport.Width / Math.Max(1, view.Viewport.Height);
        f32[78] = view.Upscaling?.RenderScale ?? 1f;
        f32[79] = fogMode != 0u ? postProcess!.FogDensity : 0f;

        f32[80] = envMaxMip;
        f32[81] = envIntensity;
        f32[82] = envRotCos;
        f32[83] = envRotSin;

        return bytes;
    }

    /// <summary>The View a local light draws one shadow tile with: the tile's clip matrix, the light as the eye, a square target.</summary>
    internal static void PackLocalShadow(Span<float> into, ReadOnlySpan<float> clipFromWorld, Vector3 light, float time)
    {
        into.Clear();
        clipFromWorld.CopyTo(into.Slice(32, 16));
        light.CopyTo(into.Slice(48, 3));
        into[51] = 1f;
        into[76] = time;
        into[77] = 1f;
        into[78] = 1f;
    }
}
