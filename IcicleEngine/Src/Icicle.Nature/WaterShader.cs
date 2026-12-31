using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Materials;
using Icicle.Render.Shaders;

namespace Icicle.Nature;

/// <summary>How water looks and moves: the Shading Model <c>icicle.water</c>, whose Materials the engine makes, one for each <see cref="Water"/>.</summary>
internal static class WaterShader
{
    /// <summary>How many cells of the smallest size there are to the longest wave.</summary>
    public const float CellsToAWave = 128f;

    private static readonly ShaderLibrary Library = new("icicle_water", new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["./lib.wesl"] = string.Create(CultureInfo.InvariantCulture, $$"""
import icicle_water_params::Params;
import icicle::shading::{SurfaceInput, LightSample, Transmission, Through, VertexInput, eye};
import icicle::gi::{irradiance, reflection};
import icicle::pbr::ggx;
import icicle::frame::time;

const pi = 3.14159265;

struct Surface {
  // Toward the side it is seen from.
  n: vec3f,
  // How steep the waves are that are too small to see here, on average.
  unseen: f32,
  // How many meters a pixel covers.
  pixel: f32,
  position: vec3f,
  color: vec3f,
  // What a meter of the water takes of the light, as the exponent of e.
  absorbed: vec3f,
  foam: f32,
  flow: vec2f,
  from_above: bool,
}

struct Waves {
  height: f32,
  slope: vec2f,
  // The mean square of the slopes that are left out.
  unseen: f32,
}

// The waves at a place, as `WaterWaves.HeightAt` in C#. One is left out by and by where `size` is from `fades.x` to `fades.y` of its length.
fn waves_at(p: Params, at: vec2f, size: f32, fades: vec2f) -> Waves {
  let all = array<vec4f, 8>(p.wave0, p.wave1, p.wave2, p.wave3, p.wave4, p.wave5, p.wave6, p.wave7);
  var sum = Waves(0.0, vec2f(0.0), 0.0);
  for (var i = 0u; i < 8u; i++) {
    let w = all[i];
    let shown = 1.0 - smoothstep(fades.x, fades.y, size * length(w.xy) / (2.0 * pi));
    let bends = {{WaterWaves.Across:F2}} * vec2f(-w.y, w.x) + {{WaterWaves.Along:F2}} * w.xy;
    let bend = dot(at, bends) + {{WaterWaves.Apart:F1}} * f32(i);
    let x = dot(at, w.xy) + {{WaterWaves.Bend:F1}} * sin(bend) - w.w * time();
    let s = 0.5 * sin(x) + 0.5;
    let steep = w.z * length(w.xy);
    sum.height += shown * (2.0 * w.z * s * s - 0.75 * w.z);
    sum.slope += shown * 2.0 * w.z * s * cos(x) * (w.xy + {{WaterWaves.Bend:F1}} * cos(bend) * bends);
    sum.unseen += (1.0 - shown * shown) * 0.5 * steep * steep;
  }
  return sum;
}

// A vertex of the rings goes to its place in the box and up to the waves there. Toward the end of a ring those between two
// vertices of the next ring slide to one of them, so that both have the same edge.
fn deform(p: Params, i: VertexInput) -> vec3f {
  let along = p.box_turn.xy;
  let across = vec2f(-along.y, along.x);
  let level = round(log2(distance(i.position.xz, i.origin.xz) / (length(i.uv0) * p.box_center.w)));
  let cell = ldexp(p.box_center.w, i32(level));
  let from_center = i.position.xz - p.box_center.xz;
  let number = round(vec2f(dot(from_center, along), dot(from_center, across)) / cell);
  let far = distance(eye(), vec3f(i.position.x, p.box_center.y, i.position.z)) / (cell * {{WaterRings.Cells * WaterRings.Reach:F1}});
  let between = number - 2.0 * floor(number * 0.5);
  let local = clamp((number - between * smoothstep({{WaterRings.SlideFrom:F2}}, {{WaterRings.SlideTo:F2}}, far)) * cell, -p.box_turn.zw, p.box_turn.zw);
  let at = p.box_center.xz + along * local.x + across * local.y;
  let height = waves_at(p, at, distance(eye(), vec3f(at.x, p.box_center.y, at.y)), vec2f(6.0, 9.0)).height;
  return vec3f(at.x, p.box_center.y + height, at.y) - i.position;
}

fn hash(p: vec2f) -> f32 {
  let q = fract(p * vec2f(0.1031, 0.1030));
  let r = q + dot(q, q.yx + 33.33);
  return fract((r.x + r.y) * r.x);
}

fn noise(p: vec2f) -> f32 {
  let i = floor(p);
  let f = p - i;
  let u = f * f * (3.0 - 2.0 * f);
  return mix(mix(hash(i), hash(i + vec2f(1.0, 0.0)), u.x), mix(hash(i + vec2f(0.0, 1.0)), hash(i + vec2f(1.0, 1.0)), u.x), u.y);
}

// What `noise` rises by along both axes.
fn noise_slope(p: vec2f) -> vec2f {
  let i = floor(p);
  let f = p - i;
  let u = f * f * (3.0 - 2.0 * f);
  let a = hash(i);
  let b = hash(i + vec2f(1.0, 0.0));
  let c = hash(i + vec2f(0.0, 1.0));
  let both = a - b - c + hash(i + vec2f(1.0, 1.0));
  return 6.0 * f * (1.0 - f) * vec2f(b - a + both * u.y, c - a + both * u.x);
}

// Ripples of one size, `count` to a meter, that run along `way`, as long as they are larger than a pixel.
fn ripples(at: vec2f, count: f32, turn: vec2f, way: vec2f, pixel: f32) -> vec2f {
  let shown = 1.0 - smoothstep(0.15, 0.6, pixel * count);
  if (shown == 0.0) { return vec2f(0.0); }
  let across = vec2f(-turn.y, turn.x);
  let g = noise_slope(vec2f(dot(at, turn), dot(at, across)) * count + way * time());
  return shown * (turn * g.x + across * g.y);
}

fn surface(p: Params, i: SurfaceInput) -> Surface {
  let at = i.position.xz;
  let far = distance(i.position, eye());
  let v = (eye() - i.position) / far;
  // As on the calm surface, so that the edge of a wave does not count as far away.
  let pixel = far * min(max(length(dpdx(v)), length(dpdy(v))), 0.05) / max(abs(v.y), 0.03);
  let waves = waves_at(p, at, pixel, vec2f(0.15, 0.5));
  // The wind ruffles it more in some places than in others, and the current takes the ripples along.
  let drift = at - p.flow * time();
  let ruffled = 0.05 * mix(0.3, 1.2, smoothstep(0.3, 0.7, noise(drift * 0.043) * 0.6 + noise(drift * 0.19) * 0.4));
  let small = ripples(drift, 2.3, vec2f(1.0, 0.0), vec2f(0.6, 0.35), pixel)
    + 0.7 * ripples(drift, 5.3, vec2f(0.6, 0.8), vec2f(-0.8, 0.5), pixel)
    + 0.5 * ripples(drift, 13.0, vec2f(-0.8, 0.6), vec2f(0.7, 0.9), pixel);
  let slope = waves.slope + ruffled * small;
  var n = normalize(vec3f(-slope.x, 1.0, -slope.y));
  // Over the water every side counts as the upper one: of a triangle thinner than a pixel one cannot say which it is.
  let over = eye().y - p.box_center.y;
  let from_above = i.front_facing || over > p.reach || (over > -p.reach && over > waves_at(p, eye().xz, 0.0, vec2f(6.0, 9.0)).height);
  if (!from_above) { n = -n; }
  // A slope that would show its back where the mesh is flat enough to be seen is bent up to the eye.
  n = normalize(n + v * max(0.04 - dot(n, v), 0.0));
  let unseen = waves.unseen + ruffled * ruffled * smoothstep(0.05, 0.4, pixel);
  return Surface(
    n,
    sqrt(unseen),
    pixel,
    i.position,
    p.color,
    // The color that water shows is the one it takes least of.
    mix(vec3f(2.9), vec3f(0.7), p.color / max(max(p.color.r, max(p.color.g, p.color.b)), 1e-4)) / p.clarity,
    p.foam,
    p.flow,
    from_above,
  );
}

// The light that goes into the water, gathered from the lights.
var<private> entering: vec3f;

// Of the light, what the surface mirrors: all of it where one looks at the surface from below so flat that none comes through.
fn fresnel(s: Surface, v: vec3f) -> f32 {
  var c = saturate(dot(s.n, v));
  if (!s.from_above) {
    let out = 1.0 - 1.777 * (1.0 - c * c);
    if (out <= 0.0) { return 1.0; }
    c = sqrt(out);
  }
  // Unseen slopes that lean toward the eye hide the others, so rough water never mirrors as much as a smooth surface at a flat angle.
  let x = 1.0 - sqrt(c * c + s.unseen * s.unseen);
  return 0.02 + 0.98 * x * x * x * x * x;
}

fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  // What casts a shadow on the surface does not darken what the surface mirrors on its lower side.
  entering += l.color * select(1.0, l.shadow, s.from_above) * saturate(l.direction.y) / pi;
  let ndl = saturate(dot(s.n, l.direction));
  let a = max(1.4 * s.unseen, 0.012);
  return l.color * l.shadow * ndl * min(ggx(s.n, normalize(l.direction + v), a, max(ndl, 1e-3), max(dot(s.n, v), 1e-3)), 400.0) * fresnel(s, v);
}

fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }

fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit, 1.0); }

// The waves bend the view. What a calm surface does as well is left out: it would show the ground where a thing that floats hides it.
fn transmission(s: Surface, v: vec3f, scale: f32) -> Transmission {
  let calm = vec3f(0.0, select(-1.0, 1.0, s.from_above), 0.0);
  let eta = select(1.333, 0.75, s.from_above);
  return Transmission(refract(-v, s.n, eta) - refract(-v, calm, eta), 0.0, vec3f(1.0));
}

// Waves hide what they would mirror from below the horizon, and unseen slopes that lean toward the eye mirror what is higher.
fn mirror(s: Surface, v: vec3f) -> vec3f {
  let r = reflect(-v, s.n);
  if (!s.from_above) { return normalize(vec3f(r.x, min(r.y, -0.02), r.z)); }
  return normalize(vec3f(r.x, length(vec2f(max(r.y, 0.0), 0.02 + 2.0 * s.unseen)), r.z));
}

fn through(s: Surface, i: SurfaceInput, v: vec3f, seen: vec3f, mirrored: vec4f) -> Through {
  let f = fresnel(s, v);
  let light = irradiance(vec3f(0.0, 1.0, 0.0)) + entering;
  let deep = s.color * light;
  // Overhead one sees out through the surface, and further off it mirrors the water and what is in it.
  if (!s.from_above) { return Through(vec3f(1.0 - f), mix(deep, mirrored.rgb, 0.6 * mirrored.a) * f); }
  // How deep the water is under what one sees through it. What lies level behind the top of a wave, or higher, does not tell: the further it is, the deeper.
  let depth = max(-seen.y, 0.05 * length(seen));
  // Light goes steeper in water than one looks at it.
  let left = exp(s.absorbed * depth / refract(-v, vec3f(0.0, 1.0, 0.0), 0.75).y);
  let toward = mirror(s, v);
  let sky = mix(reflection(normalize(toward + v), v, clamp(sqrt(s.unseen), 0.05, 0.5), vec3f(f)), mirrored.rgb * f, mirrored.a);
  // Foam lies where it is shallow, in patches that thin out and in lines that run up to the shore.
  let shallow = 1.0 - depth / max(s.foam, 1e-4);
  var foam = 0.0;
  if (shallow > 0.0) {
    let drift = s.position.xz - s.flow * time();
    let patches = mix(0.65 * noise(drift * 4.0 + time() * 0.3) + 0.35 * noise(drift * 11.0 - time() * 0.4), 0.5, smoothstep(0.1, 0.5, s.pixel * 4.0));
    let lines = 0.15 * sin(shallow * 9.0 - time() * 1.5);
    foam = smoothstep(0.0, 0.4, shallow * 1.1 + patches + lines * shallow - 1.05);
  }
  let open = (1.0 - f) * (1.0 - foam);
  return Through(left * open, deep * (1.0 - left) * open + sky * (1.0 - foam) + 0.8 * light * foam);
}

fn coverage(p: Params, i: SurfaceInput) -> f32 { return 1.0; }
"""),
    });

    private static KeyValuePair<string, MaterialField> Param(string name, FieldSchema type, params ReadOnlySpan<float> value) =>
        KeyValuePair.Create(name, MaterialSchema.Param(type, new ParamOptions { Default = value.Length == 1 ? JsonValue.Create((double)value[0]) : Vec(value), Title = name }));

    private static JsonArray Vec(params ReadOnlySpan<float> value)
    {
        var array = new JsonArray();
        foreach (var number in value) array.Add((JsonNode)JsonValue.Create((double)number));
        return array;
    }

    public static ShadingModelDefinition Model { get; } = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "icicle.water",
        Shader = new ShadingModelShader(Library, "icicle_water"),
        Schema =
        [
            .. Enumerable.Range(0, WaterWaves.Count).Select(static i => Param($"wave{i}", FieldSchema.Vec4f, 0f, 0f, 0f, 0f)),
            // X, height and Z of the middle of the calm surface, and the size of the smallest cells.
            Param("boxCenter", FieldSchema.Vec4f, 0f, 0f, 0f, 1f),
            // The way of the box's own X, and half its length and width.
            Param("boxTurn", FieldSchema.Vec4f, 1f, 0f, 0f, 0f),
            Param("color", FieldSchema.Vec3f, 0f, 0f, 0f),
            Param("clarity", FieldSchema.F32, 0f),
            Param("flow", FieldSchema.Vec2f, 0f, 0f),
            Param("foam", FieldSchema.F32, 0f),
            Param("reach", FieldSchema.F32, 0f),
        ],
        Functions = ["coverage", "deform", "through"],
        Parts = [new ShadingModelPart(ShadingModelPart.Transmission, "clarity")],
        Participates = static (pass, _) => pass == "icicle.transparent",
        DeformReach = static p => JsonSchemaValidator.TryGetDouble(p["reach"], out var reach) ? (float)reach : 0f,
    });

    public static MaterialData MaterialOf(in WaterBody body)
    {
        var water = body.Water;
        var half = body.IsSea ? new Vector2(1e9f) : body.Half;
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["boxCenter"] = Vec(body.Center.X, body.Center.Y, body.Center.Z, CellOf(water)),
            ["boxTurn"] = Vec(body.Along.X, body.Along.Y, half.X, half.Y),
            ["color"] = Vec(water.Color.X, water.Color.Y, water.Color.Z),
            ["clarity"] = (double)water.Clarity,
            ["flow"] = Vec(water.Flow.X, water.Flow.Y),
            ["foam"] = (double)water.Foam,
            // A still pond takes part as well: its vertices slide to the edge of the box.
            ["reach"] = (double)MathF.Max(water.WaveHeight, 0.01f),
        };
        for (var i = 0; i < WaterWaves.Count; i++) values[$"wave{i}"] = Vec(body.Waves[i].X, body.Waves[i].Y, body.Waves[i].Z, body.Waves[i].W);
        return MaterialData.Create(Model, values, new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true });
    }

    /// <summary>The size of the smallest cells of the grid. A still pond needs no fine ones.</summary>
    public static float CellOf(in Water water) => water.WaveHeight > 0f ? water.WaveLength / CellsToAWave : 1f;
}
