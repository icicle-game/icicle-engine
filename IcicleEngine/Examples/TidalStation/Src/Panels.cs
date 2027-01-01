using System;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.Materials;

internal static partial class Surfaces
{
    /// <summary>
    /// What the machines tell: a row for each, which <see cref="Telemetry"/> writes. The load of the last minute in 121 steps, and behind it how
    /// fast the machine turns and whether it is switched on.
    /// </summary>
    private const string Feed = """
import icicle_texture::sample_level;

const minute = 120.0;

fn told(map: u32, unit: u32, column: f32) -> f32 {
  let pair = sample_level(map, (vec2f(column, f32(unit)) + 0.5) / vec2f(128.0, 8.0), 0.0).rg;
  return (pair.r * 256.0 + pair.g) / 257.0;
}
fn load_of(map: u32, unit: u32, step: f32) -> f32 { return told(map, unit, clamp(step, 0.0, minute)); }
fn speed_of(map: u32, unit: u32) -> f32 { return told(map, unit, 124.0); }
fn running(map: u32, unit: u32) -> bool { return told(map, unit, 125.0) > 0.5; }
""";

    private const string Glowing = """
import icicle::shading::{SurfaceInput, LightSample};

struct Surface { light: vec3f }

fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return s.light; }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit, 1.0); }
""";

    private static System.Collections.Generic.KeyValuePair<string, MaterialField> Machines =>
        Texture("feed", "Machines", "What the machines tell. The game writes it while it runs.");

    /// <summary>The monitors over the desk, one for each machine, from west to east.</summary>
    public static ShadingModelDefinition Display { get; } = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "tide.display",
        Shader = new(Library("tide_display", ("feed", Feed), ("lib", $$"""
import tide_display_params::Params;
import tide_display::feed::{minute, load_of, speed_of, running};
import icicle_texture::sample_level;
{{Glowing}}
fn texel(p: Params, at: vec2f, lod: f32) -> vec3f { return sample_level(p.panels, at / 2048.0, lod).rgb; }

fn surface(p: Params, i: SurfaceInput) -> Surface {
  let unit = u32(clamp(floor((i.position.x + 6.0) * 0.5), 0.0, 5.0));
  // In pixels of the picture that is laid out for a monitor in the texture.
  let at = clamp(vec2f((i.position.x + 5.21 - 2.0 * f32(unit)) / 1.29 + 0.5, 0.5 - (i.position.y - 1.72) / 0.782), vec2f(0.002), vec2f(0.998)) * vec2f(1024.0, 620.0);
  let pixel = sqrt(max(length(i.position_ddx) * length(i.position_ddy), 1e-12));
  let lod = clamp(log2(630.0 * pixel), 0.0, 5.0);
  var color = texel(p, at + vec2f(f32(unit % 2u) * 1024.0, f32(unit / 2u) * 620.0), lod);
  let on = running(p.feed, unit);
  let speed = speed_of(p.feed, unit);
  let power = load_of(p.feed, unit, minute);
  let accent = select(vec3f(1.0, 0.27, 0.044), vec3f(0.04, 0.79, 0.63), on);
  // The word for its state.
  if (at.x > 784.0 && at.x < 1002.0 && at.y > 5.0 && at.y < 69.0) {
    let state = select(select(2.0, 1.0, speed > 0.0), select(3.0, 0.0, speed >= 1.0), on);
    color = texel(p, at + vec2f(540.0 + state * 230.0 - 784.0, 1870.0), lod);
  }
  // Three numbers with a bar under each.
  if (at.y > 131.0 && at.y < 218.0) {
    let column = clamp(floor((at.x - 22.0) / 332.0), 0.0, 2.0);
    let along = at.x - 41.0 - column * 332.0;
    let share = vec3f(power, speed, power * 0.85 + speed * 0.15)[u32(column)];
    if (along > 0.0 && along < 144.0 && at.y < 210.0) {
      let value = round(share * vec3f(144.0, 96.0 + 5.4 * f32(unit), 305.0)[u32(column)]);
      let index = floor(along / 48.0);
      let digit = floor(value / vec3f(100.0, 10.0, 1.0)[u32(index)]) % 10.0;
      color += texel(p, vec2f(along % 48.0 + digit * 48.0, at.y + 1733.0), lod);
    }
    if (at.y >= 210.0 && along > 0.0 && along < share * 275.0) { color = accent; }
  }
  // The load of the last minute.
  let soft = clamp(exp2(lod) * 0.68, 1.0, 7.0);
  let chart = (at.x - 79.0) / 564.0;
  if (chart >= 0.0 && chart <= 1.0 && at.y > 298.0 && at.y < 510.0) {
    let time = chart * minute;
    let from_line = at.y - (503.0 - 200.0 * mix(load_of(p.feed, unit, floor(time)), load_of(p.feed, unit, floor(time) + 1.0), fract(time)));
    color += accent * (1.0 - smoothstep(1.0, 2.0 + soft, abs(from_line)));
    if (from_line > 0.0 && at.y < 503.0) { color += accent * 0.12 * exp(-from_line * 0.017); }
  }
  // The hand of the gauge.
  let hand = vec2f(cos(2.548 + 4.328 * power), sin(2.548 + 4.328 * power));
  let from_hub = at - vec2f(845.0, 442.0);
  let from_hand = length(from_hub - hand * clamp(dot(hand, from_hub), 0.0, 91.0));
  color += vec3f(1.0, 0.47, 0.08) * (1.0 - smoothstep(2.0, 3.0 + soft, min(from_hand, length(from_hub) - 6.0)));
  return Surface(color * 1.38 + vec3f(0.005, 0.009, 0.013));
}
""")), "tide_display"),
        Schema = [Texture("panels", "Panels", "The pictures of the six monitors, with the digits and the words under them."), Machines],
    });

    /// <summary>The lamps on a machine, which pulse in their own color while it is on and are a dull red while it is off.</summary>
    public static ShadingModelDefinition Beacon { get; } = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "tide.beacon",
        Shader = new(Library("tide_beacon", ("feed", Feed), ("lib", $$"""
import tide_beacon_params::Params;
import tide_beacon::feed::running;
import icicle::frame::time;
{{Glowing}}
fn surface(p: Params, i: SurfaceInput) -> Surface {
  let unit = 2u * u32(round(clamp((-i.position.z - 10.0) / 14.0, 0.0, 2.0))) + select(0u, 1u, i.position.x > 0.0);
  let color = i.color.rgb * i.color.rgb;
  return Surface(select(vec3f(1.41, 0.076, 0.013), color * (3.8 + 0.84 * sin(4.0 * time() + f32(unit))), running(p.feed, unit)));
}
""")), "tide_beacon"),
        Schema = [Machines],
    });

    /// <summary>Water that shoots down a spillway and breaks up into foam.</summary>
    public static ShadingModelDefinition Spillway { get; } = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "tide.spillway",
        Shader = new(Library("tide_spillway", ("weather", Weather), ("lib", """
import tide_spillway_params::Params;
import tide_spillway::weather::{grain, pixel_of};
import icicle::shading::{SurfaceInput, LightSample, VertexInput, eye};
import icicle::gi::irradiance;
import icicle::frame::time;

struct Surface { body: vec3f, n: vec3f, rough_n: vec3f }

// How far down the chute, moving with the water.
fn stream(p: vec3f) -> vec2f { return vec2f(p.x, p.z - 11.3 * time()); }

fn bulge(at: vec2f) -> vec2f {
  return vec2f(sin(at.x * 2.1 + 1.7 * sin(at.y * 0.9)) * sin(at.y * 1.3 + at.x), sin(at.x * 3.7 - at.y * 0.8) * cos(at.y * 2.3 + 1.3 * at.x));
}

fn deform(p: Params, i: VertexInput) -> vec3f {
  let noise = 0.35 * bulge(stream(i.position));
  return vec3f(noise.y * 0.16, noise.x * 0.68, noise.x * 0.31) * smoothstep(-59.0, -46.0, i.position.z) * p.swell;
}

fn surface(p: Params, i: SurfaceInput) -> Surface {
  let n = normalize(i.normal);
  let at = stream(i.position);
  let v = normalize(eye() - i.position);
  let f = grain(p.grain, at * vec2f(0.36, 0.047), 0.7).rg - 0.5 + 0.41 * (grain(p.grain, at * vec2f(0.91, 0.16), 1.3).rg - 0.5);
  let spray = grain(p.grain, at * vec2f(1.68, 0.43) + 0.04 * f, log2(max(pixel_of(i) * 746.0, 0.1))).r;
  let core = grain(p.grain, at * vec2f(0.042, 0.015) + f * 0.017, 1.0).r;
  let foam = smoothstep(-58.0, -45.0, i.position.z) * 0.81 + (spray - 0.5) * 0.64 + f.x * 0.63 + f.y * 0.36 + core * 0.48 - 0.19;
  let clear = vec3f(0.028, 0.108, 0.102) + vec3f(0.24, 0.36, 0.38) * pow(1.0 - max(0.0, dot(n, v)), 3.0);
  return Surface(mix(clear, vec3f(0.96, 1.17, 1.24) * (0.36 + 0.88 * spray), smoothstep(-0.07, 0.84, foam)), n, normalize(n + vec3f(f, 0.08)));
}

fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  let glint = pow(saturate(dot(reflect(-v, s.rough_n), l.direction)), 48.0);
  return l.color * l.shadow * (0.07 * s.body + 0.16 * glint);
}
fn indirect(s: Surface, v: vec3f) -> vec3f { return s.body * irradiance(vec3f(0.0, 1.0, 0.0)) * 0.75; }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit, 1.0); }
""")), "tide_spillway"),
        Functions = ["deform"],
        DeformReach = static p => p["swell"]?.GetValue<double>() is > 0 and var swell ? .8f * (float)swell : 0f,
        Schema = [Grain, Share("swell", "Swell", 1, "How much the water heaves on its way down.")],
    });
}
