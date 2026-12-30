using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Render.ForwardPlus;

namespace Icicle.Render.Fog;

/// <summary>The fog between the eye and what it sees: the <c>Fog</c> record of a uniform block and the WESL that reads it.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct FogUniform
{
    public const int Words = 16;
    public const uint Slices = 64;

    public Vector3 Color { get; init; }
    public uint Mode { get; init; }
    public float Start { get; init; }
    public float End { get; init; }
    public float Density { get; init; }
    public float MaxOpacity { get; init; }
    public float Height { get; init; }
    public float HeightFalloff { get; init; }
    public float Scattering { get; init; }
    public float Anisotropy { get; init; }
    /// <summary>The direction all rays share in an orthographic View; zero where they part from the eye.</summary>
    public Vector3 Parallel { get; init; }
    /// <summary>How many meters the froxels of <see cref="VolumetricFog"/> reach; 0 when the View has none.</summary>
    public float VolumeRange { get; init; }

    public static FogUniform Of(CameraView view, PostProcessSettings? post, float volumeRange) =>
        post is null || (post.FogMode == FogMode.None && volumeRange == 0f)
            ? default
            : new FogUniform
            {
                Color = post.FogColor,
                Mode = (uint)post.FogMode,
                Start = post.FogStart,
                End = post.FogEnd,
                Density = post.FogDensity,
                MaxOpacity = post.FogMaxOpacity,
                Height = post.FogHeight,
                HeightFalloff = post.FogHeightFalloff,
                Scattering = post.FogScattering,
                Anisotropy = post.FogAnisotropy,
                Parallel = view.IsOrthographic ? view.Forward : default,
                VolumeRange = volumeRange,
            };

    public const string Wesl = """
struct Fog {
  color: vec3f,
  mode: u32,
  start: f32,
  end: f32,
  density: f32,
  max_opacity: f32,
  height: f32,
  height_falloff: f32,
  scattering: f32,
  anisotropy: f32,
  parallel: vec3f,
  volume_range: f32,
}

const fog_none = 0u;
const fog_linear = 1u;
const fog_exp2 = 2u;
const fog_height = 3u;
// How far a ray that meets nothing goes through the height fog.
const fog_sky_distance = 1e5;
// How many froxels lie behind each other: `Slices` in C#.
const fog_slices = 64.0;

// The way from where a pixel looks out to what it sees.
struct FogRay {
  dir: vec3f,
  dist: f32,
  start_y: f32,
}

// `along` leads from the eye to the point seen.
fn fog_ray(fog: Fog, eye_y: f32, along: vec3f) -> FogRay {
  if (any(fog.parallel != vec3f(0.0))) {
    let dist = max(dot(along, fog.parallel), 0.0);
    return FogRay(fog.parallel, dist, eye_y + along.y - fog.parallel.y * dist);
  }
  let dist = length(along);
  return FogRay(along / max(dist, 1e-6), dist, eye_y);
}

// Henyey-Greenstein: the part of the light from `cos_angle` off the ray that one scattering sends to the eye.
fn fog_phase(cos_angle: f32, anisotropy: f32) -> f32 {
  let g2 = anisotropy * anisotropy;
  return (1.0 - g2) / (12.5663706 * pow(max(1.0 + g2 - 2.0 * anisotropy * cos_angle, 1e-4), 1.5));
}

// The integral of density * exp(-falloff * (y - height)) over a ray that starts at `start_y` and climbs `rise` per meter.
fn fog_height_depth(fog: Fog, start_y: f32, rise: f32, dist: f32) -> f32 {
  let near = -fog.height_falloff * (start_y - fog.height);
  let drop = fog.height_falloff * rise * dist;
  // The exponents stop where the fog has long been opaque and a float still holds the product.
  let at_near = exp(min(near, 60.0));
  var mean = at_near * (1.0 - 0.5 * drop);
  if (abs(drop) > 1e-2) { mean = (at_near - exp(min(near - drop, 60.0))) / drop; }
  return max(fog.density * dist * mean, 0.0);
}

// The fog along a ray: rgb is the light it adds, a the part of what is behind that it hides.
fn fog_along(fog: Fog, ray: FogRay, to_sun: vec3f, sun_color: vec3f) -> vec4f {
  var hidden = 0.0;
  var light = fog.color;
  if (fog.mode == fog_linear) {
    hidden = saturate((ray.dist - fog.start) / max(fog.end - fog.start, 1e-4));
  } else if (fog.mode == fog_exp2) {
    let fd = ray.dist * fog.density;
    hidden = 1.0 - exp(-(fd * fd));
  } else if (fog.mode == fog_height) {
    hidden = 1.0 - exp(-fog_height_depth(fog, ray.start_y, ray.dir.y, ray.dist));
    light += sun_color * (fog.scattering * fog_phase(dot(ray.dir, normalize(to_sun)), fog.anisotropy));
  }
  return vec4f(light * hidden, hidden);
}

fn has_fog(fog: Fog) -> bool {
  return fog.mode != fog_none || fog.volume_range > 0.0;
}

// What the froxels hold in front of a point `dist` meters away. They thicken with the square of the distance.
fn fog_in_volume(fog: Fog, volume: texture_2d_array<f32>, smp: sampler, uv: vec2f, dist: f32) -> vec4f {
  if (fog.volume_range == 0.0) { return vec4f(0.0); }
  let at = sqrt(saturate(dist / fog.volume_range)) * fog_slices;
  let behind = floor(at);
  let up_to_near = textureSampleLevel(volume, smp, uv, i32(max(behind - 1.0, 0.0)), 0.0) * min(behind, 1.0);
  let up_to_far = textureSampleLevel(volume, smp, uv, i32(min(behind, fog_slices - 1.0)), 0.0);
  return mix(up_to_near, up_to_far, at - behind);
}

// All the fog a ray goes through: what the froxels hold of it, then the rest.
fn fog_before(fog: Fog, in_volume: vec4f, ray: FogRay, to_sun: vec3f, sun_color: vec3f) -> vec4f {
  var rest = ray;
  // The froxels hold the height fog, and never the fog by distance.
  if (fog.volume_range > 0.0 && fog.mode == fog_height) {
    let passed = min(ray.dist, fog.volume_range);
    rest = FogRay(ray.dir, ray.dist - passed, ray.start_y + ray.dir.y * passed);
  }
  let all = in_volume + fog_along(fog, rest, to_sun, sun_color) * (1.0 - in_volume.a);
  return all * min(1.0, fog.max_opacity / max(all.a, 1e-6));
}

""";
}
