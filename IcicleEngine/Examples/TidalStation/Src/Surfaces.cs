using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Materials;
using Icicle.Render.Shaders;

/// <summary>What the surfaces of the station look like. The engine lights them, as it does its own.</summary>
internal static partial class Surfaces
{
    private static ShaderLibrary Library(string name, params ReadOnlySpan<(string Module, string Source)> modules)
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (module, source) in modules) sources[$"./{module}.wesl"] = source;
        return new(name, sources);
    }

    private static KeyValuePair<string, MaterialField> Texture(string name, string title, string doc) =>
        KeyValuePair.Create(name, MaterialSchema.Param(MaterialField.Texture, new ParamOptions { Title = title, Doc = doc }));

    private static KeyValuePair<string, MaterialField> Share(string name, string title, double value, string doc) =>
        KeyValuePair.Create(name, MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(value), Min = 0, Max = 1, Title = title, Doc = doc }));

    private static KeyValuePair<string, MaterialField> Grain =>
        Texture("grain", "Grain", "Red is large patches, green and blue the slope of ripples, alpha grit.");

    /// <summary>What the lit surfaces share: the light is that of the engine's own <c>icicle.pbr</c>.</summary>
    private const string Lit = """
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return icicle::pbr::direct(s, l, v); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return icicle::pbr::indirect(s, v); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return icicle::pbr::resolve(s, lit, v); }
fn decal(s: Surface, d: DecalLayer) -> Surface { return icicle::pbr::decal(s, d); }
""";

    private const string Weather = """
import icicle::shading::SurfaceInput;
import icicle_texture::sample_level;

fn grain(map: u32, at: vec2f, lod: f32) -> vec4f { return sample_level(map, at, max(lod, 0.0)); }

// How many meters of the surface a pixel covers.
fn pixel_of(i: SurfaceInput) -> f32 { return sqrt(max(length(i.position_ddx) * length(i.position_ddy), 1e-12)); }

fn random(at: vec2f) -> f32 { return fract(52.982 * fract(dot(at, vec2f(0.06711056, 0.00583715)))); }

// The plane of the world that a surface faces most, for textures that no mesh has coordinates for.
struct Plane { uv: vec2f, right: vec3f, up: vec3f, level: bool }

fn plane_of(p: vec3f, n: vec3f) -> Plane {
  let v = abs(n);
  let side = v.x > v.z;
  let level = v.y > max(v.x, v.z);
  return Plane(
    select(vec2f(select(p.x, p.z, side), p.y), p.xz, level),
    select(vec3f(1.0, 0.0, 0.0), vec3f(0.0, 0.0, 1.0), side && !level),
    select(vec3f(0.0, 1.0, 0.0), vec3f(0.0, 0.0, 1.0), level),
    level,
  );
}

// Three sizes of the grain on it, the coarse, the middle and the fine one.
struct Worn { a: vec4f, b: vec4f, c: vec4f, lod: f32, rough: f32, scratch: f32, slope: vec2f }

fn worn(map: u32, at: vec2f, pixel: f32) -> Worn {
  let lod = log2(max(pixel * 99.0, 0.08));
  let a = grain(map, at * 0.126, lod);
  let b = grain(map, at * 0.47, lod + 1.9);
  let c = grain(map, at * 1.7, lod + 3.8);
  return Worn(a, b, c, lod, 0.51 * a.r + 0.32 * b.r + 0.17 * c.r,
    grain(map, at * vec2f(1.16, 0.065), lod + 2.0).r - 0.5,
    (b.gb - 0.5) * 0.57 + (c.gb - 0.5) * 0.43);
}

fn bent(n: vec3f, on: Plane, slope: vec2f) -> vec3f { return normalize(n + on.right * slope.x + on.up * slope.y); }
""";

    private const string LitImports = """
import icicle::pbr::plain_surface;
import icicle::shading::{SurfaceInput, LightSample, DecalLayer};
alias Surface = icicle::pbr::Surface;
""";

    /// <summary>Cast concrete: slabs with seams, holes of the formwork, streaks that ran down, and puddles on the ground outside.</summary>
    public static ShadingModelDefinition Concrete { get; } = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "tide.concrete",
        Shader = new(Library("tide_concrete", ("weather", Weather), ("lib", $$"""
import tide_concrete_params::Params;
import tide_concrete::weather::{grain, pixel_of, random, plane_of, worn, bent};
{{LitImports}}{{Lit}}
fn surface(p: Params, i: SurfaceInput) -> Surface {
  let n = normalize(i.normal);
  let at = i.position;
  let on = plane_of(at, n);
  let pixel = pixel_of(i);
  let w = worn(p.grain, on.uv, pixel);
  let r = w.rough;
  let slab = select(vec2f(2.35, 1.18), vec2f(2.7, 3.36), on.level);
  let block = on.uv / slab;
  let cell = (fract(block + 0.5) - 0.5) * slab;
  let clear = abs(cell);
  let edge = min(clear.x, clear.y);
  let soft = min(0.075, pixel * 0.42);
  let seam = (1.0 - smoothstep(0.002, 0.009 + soft, edge)) * 0.014 / (0.014 + soft);
  let wide = 1.0 - smoothstep(0.0, 0.046 + soft, edge);
  let streaks = grain(p.grain, on.uv * vec2f(0.51, 0.016), w.lod + 1.0).r;
  var color = i.color.rgb * i.color.rgb;
  color *= max(0.18, 0.46 + r * 0.89 + w.scratch * 0.19 + 0.2 * random(floor(block)) + 0.36 * (w.a.a - 0.5));
  color *= 1.0 - (0.69 * seam + 0.16 * wide) * p.seams;
  color *= mix(vec3f(1.0), vec3f(0.37, 0.27, 0.16), smoothstep(0.68, 0.94, streaks * 0.57 + w.a.r * 0.43));
  var bump = 0.07;
  if (!on.level) {
    let holes = 1.0 - smoothstep(0.016, 0.026 + soft, length(clear - vec2f(0.18, 0.175)));
    color *= 1.0 - 0.84 * holes * 0.025 / (0.025 + soft);
    color *= 0.77 + 0.23 * smoothstep(-0.25, 1.1, at.y - r * 0.7);
    bump = 0.16;
  }
  color *= 0.76 + 0.24 * smoothstep(0.2, 0.41, w.b.a) * smoothstep(0.16, 0.34, w.c.r);
  let slope = w.slope + sign(cell) * (1.0 - smoothstep(vec2f(0.0), vec2f(0.025 + soft), clear)) * 0.93 * p.seams;
  var rough = 0.71 - 0.22 * r;
  if (on.level && n.y > 0.8 && abs(at.y) < 0.11) {
    let wet = p.puddles * smoothstep(0.46, 0.65, r * 0.6 + grain(p.grain, at.xz * 0.055, w.lod).r * 0.4);
    color *= 1.0 - 0.47 * wet;
    rough = mix(rough, 0.105, wet);
    bump *= 1.0 - 0.89 * wet;
  }
  return plain_surface(color, bent(n, on, bump * slope), 0.0, rough);
}
""")), "tide_concrete"),
        Functions = ["decal"],
        Schema =
        [
            Grain,
            Share("seams", "Seams", 1, "How deep the joints between the slabs are."),
            Share("puddles", "Puddles", 1, "How wet level ground is where it lies at height 0."),
        ],
    });

    /// <summary>Metal that stood in the weather: grime, scratches, and rust where the paint is gone.</summary>
    public static ShadingModelDefinition Metal { get; } = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "tide.metal",
        Shader = new(Library("tide_metal", ("weather", Weather), ("lib", $$"""
import tide_metal_params::Params;
import tide_metal::weather::{grain, pixel_of, plane_of, worn, bent};
{{LitImports}}{{Lit}}
fn surface(p: Params, i: SurfaceInput) -> Surface {
  let n = normalize(i.normal);
  let on = plane_of(i.position, n);
  let w = worn(p.grain, on.uv, pixel_of(i));
  let wear = grain(p.grain, on.uv * vec2f(1.3, 0.17), w.lod + 1.5).r;
  let rust = smoothstep(0.71, 0.83, w.rough * 0.4 + wear * 0.3 + w.a.r * 0.3);
  let grime = mix(vec3f(1.0), vec3f(0.43, 0.38, 0.31), smoothstep(0.56, 0.8, w.rough + 0.13 * w.scratch));
  var color = i.color.rgb * i.color.rgb * grime * (0.77 + w.rough * 0.4 + (w.b.a - 0.5) * 0.22);
  color = mix(color, vec3f(0.27, 0.089, 0.028) * (0.26 + 1.7 * w.c.r), rust);
  let smooth_side = 0.18 + 0.36 * w.a.r + rust * 0.21;
  return plain_surface(color, bent(n, on, (0.046 + 0.2 * rust) * w.slope), p.metallic * (1.0 - rust), mix(smooth_side, 0.82, p.matte));
}
""")), "tide_metal"),
        Functions = ["decal"],
        Schema =
        [
            Grain,
            Share("metallic", "Metallic", 0.73, "How much of it is bare metal; rust is none."),
            Share("matte", "Matte", 0, "1 is as dull as rubber."),
        ],
    });

    /// <summary>The walls of the valley: layered rock, moss below and snow on the peaks.</summary>
    public static ShadingModelDefinition Cliff { get; } = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "tide.cliff",
        Shader = new(Library("tide_cliff", ("weather", Weather), ("lib", $$"""
import tide_cliff_params::Params;
import tide_cliff::weather::{pixel_of, plane_of, worn, bent};
import icicle::shading::eye;
import icicle_texture::sample_level;
{{LitImports}}{{Lit}}
// From the side toward which snow melts.
const sun = vec3f(-0.822, 0.429, 0.371);

// Along all three planes at once, so that nothing is drawn out on a steep wall.
fn rock(map: u32, p: vec3f, n: vec3f, lod: f32) -> vec3f {
  let w = n * n * n * n;
  let level = max(lod, 0.0);
  return (w.x * sample_level(map, p.zy, level).rgb + w.y * sample_level(map, p.xz, level).rgb + w.z * sample_level(map, p.xy, level).rgb)
    / max(0.001, w.x + w.y + w.z);
}

fn surface(p: Params, i: SurfaceInput) -> Surface {
  let n = normalize(i.normal);
  let at = i.position;
  let on = plane_of(at, n);
  let w = worn(p.grain, on.uv, pixel_of(i));
  // Leaning, so that the layers do not run level.
  let along = vec3f(at.x + 0.23 * at.z, at.y + 0.14 * at.x - 0.26 * at.z, at.z - 0.23 * at.x);
  let wall = rock(p.rock, along * 0.011, n, w.lod - 3.3);
  let face = rock(p.rock, at * 0.033 + wall.gbr * 0.033, n, w.lod - 1.44);
  let fine = rock(p.rock, along * 0.164, n, w.lod + 0.54);
  let distant = smoothstep(38.0, 149.0, distance(at, eye()));
  let fracture = mix(0.69 * fine.r + 0.31 * face.r, 0.43 * wall.r + 0.38 * face.r + 0.19 * fine.r, distant);
  let slope = 1.08 * (wall.gb - 0.5) + 1.36 * (face.gb - 0.5) + 1.13 * (fine.gb - 0.5);
  let lightness = clamp(1.0 + (fracture - 0.5) * 4.26, 0.22, 1.89);
  let sunward = dot(n, sun);
  let moss = smoothstep(0.22, 0.75, n.y + 0.54 * (wall.r - 0.5)) * (1.0 - smoothstep(35.0, 95.0, at.y));
  let silt = smoothstep(-4.0, 2.0, at.y + 0.65 * face.r);
  let ice = smoothstep(109.0, 193.0, at.y + 0.15 * at.z + n.y * 23.0 - sunward * 14.0 + (wall.r - 0.5) * 58.0);
  let snow = ice * smoothstep(0.36, 0.81, n.y + 0.57 * (face.r - 0.49) - 0.28 * sunward);
  var color = i.color.rgb * i.color.rgb * vec3f(0.67, 0.68, 0.7) * (0.5 + 0.53 * silt);
  color = mix(color, vec3f(0.055, 0.079, 0.029) * (0.64 + 0.72 * fine.r), moss * 0.94);
  color = mix(color, vec3f(0.79, 0.86, 0.93), snow);
  color *= mix(lightness, 0.58 + 0.42 * lightness, snow);
  color *= 1.0 + (w.c.a - 0.5) * 0.14 * (1.0 - distant);
  return plain_surface(color, bent(n, on, (0.82 - 0.45 * snow) * slope), 0.0, 0.9);
}
""")), "tide_cliff"),
        Functions = ["decal"],
        Schema = [Grain, Texture("rock", "Rock", "Red is how light it is, green and blue its slope.")],
    });

    /// <summary>The foam that drifts away from where the spillways meet the river, in flakes with water between them.</summary>
    public static ShadingModelDefinition Foam { get; } = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "tide.foam",
        Shader = new(Library("tide_foam", ("weather", Weather), ("lib", $$"""
import tide_foam_params::Params;
import tide_foam::weather::{grain, pixel_of};
import icicle::frame::time;
{{LitImports}}{{Lit}}
fn surface(p: Params, i: SurfaceInput) -> Surface {
  return plain_surface(vec3f(0.62, 0.71, 0.75), normalize(i.normal), 0.0, 0.8);
}

fn coverage(p: Params, i: SurfaceInput) -> f32 {
  let at = i.position.xz;
  let lane = clamp(round((at.x + 80.0) * 0.1), 0.0, 5.0);
  let wake = 1.0 - smoothstep(1.0, 10.0, distance(at, vec2f(-80.0 + 10.0 * lane, -45.3 + 0.52 * cos(lane * 18.0))));
  let drift = at - vec2f(0.12, 0.38) * time();
  let lod = log2(max(pixel_of(i) * 51.0, 1.0));
  return smoothstep(1.21, 1.56, grain(p.grain, drift * 0.137, lod + 0.52).r + 0.47 * grain(p.grain, drift * 0.7, lod + 2.8).r + 1.01 * wake);
}
""")), "tide_foam"),
        Functions = ["coverage", "decal"],
        Schema = [Grain],
    });
}
