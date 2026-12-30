using System.Globalization;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>
/// How shadows get soft edges: find what blocks the light around a point, tell from its distance how blurred its shadow is, and average
/// comparisons over that much of the map. No part of it is random, and results change evenly from pixel to pixel. The sun has a fine map
/// wherever its blur is narrow, so few texels under an exact tent do. A lamp has one map for all, whose texels a fixed spiral samples.
/// </summary>
internal static class SoftShadows
{
    /// <summary>The narrowest and the widest tent, in texels. Below, the texels of the map show; above, the taps do not reach.</summary>
    public const float Narrowest = 1.5f;
    public const float Widest = 6f;

    /// <summary>How far from a point the search for what blocks the sun sees, in texels.</summary>
    public const float Reach = 2f;

    /// <summary>The widest blur of a lamp's shadow, in texels.</summary>
    public const int WidestOfLamp = 16;

    /// <summary>A tent of this many radii spreads light as much as an evenly bright disk does.</summary>
    public const float TentOfDisk = 1.22f;

    public static readonly string Wesl = string.Create(CultureInfo.InvariantCulture, $$"""
const narrowest_blur = {{Narrowest:0.0}};
const widest_blur = {{Widest:0.0}};
const search_reach = {{Reach:0.0}};
const widest_lamp_blur = {{WidestOfLamp}}.0;

// A point in a shadow map: its place in texels, its depth, and how much the depth of its surface changes over a texel. Where that leads
// below 0, past the end of the map, nothing is there to be nearer: empty texels are 0.
struct ShadowPlace {
  at: vec2f,
  z: f32,
  layer: u32,
  slope: vec2f,
}

struct Blockers {
  // How much nearer to the light they are, in depth.
  nearer: f32,
  any: bool,
  all: bool,
}

// The texels a gather returns, from the point between them.
const gathered_x = vec4f(-0.5, 0.5, 0.5, -0.5);
const gathered_y = vec4f(0.5, 0.5, -0.5, -0.5);

// What is between the sun and the surface in the 16 texels around a point. It counts for less towards their border, and not at all where
// its own blur does not reach the point. `blur` is the radius of that in texels, for each unit of depth that something is nearer to the sun.
fn find_blockers(map: texture_depth_2d_array, nearest: sampler, place: ShadowPlace, blur: f32) -> Blockers {
  let texel = 1.0 / f32(textureDimensions(map).x);
  let corner = round(place.at);
  var sum = 0.0;
  var weights = 0.0;
  var every = true;
  for (var y = -1.0; y < 2.0; y += 2.0) {
    for (var x = -1.0; x < 2.0; x += 2.0) {
      let middle = corner + vec2f(x, y);
      let away_x = middle.x - place.at.x + gathered_x;
      let away_y = middle.y - place.at.y + gathered_y;
      let nearer = textureGather(map, nearest, middle * texel, place.layer) - max(place.z + place.slope.x * away_x + place.slope.y * away_y, vec4f(0.0));
      let weight = saturate(search_reach - abs(away_x)) * saturate(search_reach - abs(away_y));
      every = every && all(nearer > vec4f(0.0));
      let counted = select(vec4f(0.0), weight, (nearer > vec4f(0.0)) & (max(abs(away_x), abs(away_y)) <= nearer * blur + 1.0));
      sum += dot(counted, nearer);
      weights += dot(counted, vec4f(1.0));
    }
  }
  return Blockers(sum / max(weights, 1e-6), weights > 1e-6, every);
}

// The part of a tent of width 1 around 0 that is left of x.
fn tent_until(x: vec4f) -> vec4f {
  let t = clamp(x, vec4f(-1.0), vec4f(1.0));
  return 0.5 + t * (1.0 - 0.5 * abs(t));
}

// How much of the light arrives under a tent of `radius` texels, by taps of 2 x 2 texels each, 4 x 4 of them at a time.
fn blurred_shadow(map: texture_depth_2d_array, compare: sampler_comparison, place: ShadowPlace, radius: f32) -> f32 {
  let texel = 1.0 / f32(textureDimensions(map).x);
  // The sampler compares four texels at once, some of them half a texel further along the slope.
  let start_z = place.z + 0.5 * (abs(place.slope.x) + abs(place.slope.y));
  let first = floor(place.at - radius);
  let end = place.at + radius;
  let steps = vec4f(0.0, 2.0, 4.0, 6.0);
  var lit = 0.0;
  for (var part = 0u; part < 4u; part++) {
    let start = first + 8.0 * vec2f(f32(part & 1u), f32(part >> 1u));
    if (any(start >= end)) { continue; }
    let left = (start.x - place.at.x + steps) / radius;
    let top = (start.y - place.at.y + steps) / radius;
    let x0 = tent_until(left);
    let x2 = tent_until(left + 2.0 / radius);
    let y0 = tent_until(top);
    let y2 = tent_until(top + 2.0 / radius);
    let across = x2 - x0;
    let down = y2 - y0;
    // Between the middles of two texels, so that the sampler weighs them as the tent does.
    let x = start.x + steps + 0.5 + (x2 - tent_until(left + 1.0 / radius)) / max(across, vec4f(1e-6));
    let y = start.y + steps + 0.5 + (y2 - tent_until(top + 1.0 / radius)) / max(down, vec4f(1e-6));
    for (var j = 0; j < 4; j++) {
      if (down[j] <= 1e-5) { continue; }
      for (var i = 0; i < 4; i++) {
        if (across[i] <= 1e-5) { continue; }
        let at = vec2f(x[i], y[j]);
        let z = max(start_z + dot(place.slope, at - place.at), 0.0);
        lit += across[i] * down[j] * textureSampleCompareLevel(map, compare, at * texel, place.layer, z);
      }
    }
  }
  return lit;
}

// How much of a round lamp a point sees. `blur` is the radius of the blur in texels per depth that something is nearer to the lamp, and
// the map of the lamp is the part of the layer from `low` to `high`.
fn lamp_shadow(map: texture_depth_2d_array, compare: sampler_comparison, nearest: sampler, place: ShadowPlace, blur: f32, low: vec2f, high: vec2f) -> f32 {
  let texel = 1.0 / f32(textureDimensions(map).x);
  // The golden angle: however many steps along a spiral, they cover the disk evenly, and no two are in a line.
  let turn = mat2x2f(-0.7373688, 0.6754903, -0.6754903, -0.7373688);
  var toward = vec2f(1.0, 0.0);
  var sum = 0.0;
  var count = 0.0;
  for (var i = 0; i < 16; i++) {
    // All texels next to the point, where also what has little blur matters, and fewer and fewer further out.
    var step = vec2f(vec2i(i & 1, i >> 1u) * 2 - 1);
    if (i >= 4) {
      let part = f32(i - 4) / 11.0;
      step = toward * mix(2.5, widest_lamp_blur, part * part);
      toward = turn * toward;
    }
    let middle = clamp(round(place.at + step), low + 1.0, high - 1.0);
    let away_x = middle.x - place.at.x + gathered_x;
    let away_y = middle.y - place.at.y + gathered_y;
    let nearer = textureGather(map, nearest, middle * texel, place.layer) - max(place.z + place.slope.x * away_x + place.slope.y * away_y, vec4f(0.0));
    let blocks = (nearer > vec4f(0.0)) & (sqrt(away_x * away_x + away_y * away_y) <= nearer * blur + 1.5);
    let counted = select(vec4f(0.0), vec4f(1.0), blocks);
    sum += dot(counted, nearer);
    count += dot(counted, vec4f(1.0));
  }
  if (count == 0.0) { return 1.0; }
  let radius = clamp(sum / count * blur, narrowest_blur, widest_lamp_blur);
  let start_z = place.z + 0.5 * (abs(place.slope.x) + abs(place.slope.y));
  var lit = 0.0;
  for (var i = 0; i < 32; i++) {
    let away = toward * sqrt((f32(i) + 0.5) / 32.0) * radius;
    toward = turn * toward;
    lit += textureSampleCompareLevel(map, compare, clamp(place.at + away, low + 0.5, high - 0.5) * texel, place.layer, max(start_z + dot(place.slope, away), 0.0));
  }
  return lit / 32.0;
}
""");
}
