using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render;
using Icicle.Render.Features;

namespace Icicle.UI;

/// <summary>Configuration for <see cref="UiRenderer"/>.</summary>
public sealed record UiRendererOptions
{
    public required GpuSession Session { get; init; }
    public required GlyphAtlas Atlas { get; init; }
    /// <summary>Resolves the <see cref="UiSurface"/> to draw for a view; returning <see langword="null"/> draws nothing.</summary>
    public required Func<CameraView, UiSurface?> SurfaceFor { get; init; }
    /// <summary>Optional lookup for cross-app Window Textures referenced by image nodes.</summary>
    public Func<string, string, IGpuTexture?>? WindowTextures { get; init; }
    /// <summary>Frame clock in seconds used to advance UI transitions; <see langword="null"/> snaps immediately.</summary>
    public Func<double?>? Time { get; init; }
    /// <summary>Called after a frame whose UI still has active motion transitions or glyphs to retry.</summary>
    public Action? OnAnimating { get; init; }
}

/// <summary><see cref="IViewFeature"/> that draws instanced UI and optionally publishes <c>icicle.uiOverlay</c>.</summary>
public sealed class UiRenderFeature : IViewFeature
{
    public const string FeatureId = "icicle.ui.render";

    private static readonly string[] Published = [PublishedResources.UiOverlay];
    private readonly Action<IGraphBuilder, ViewContext> _setup;

    internal UiRenderFeature(Action<IGraphBuilder, ViewContext> setup) => _setup = setup;

    public string Id => FeatureId;
    public IReadOnlyList<string>? Before => null;
    public IReadOnlyList<string>? After => null;
    public IReadOnlyList<string> Publishes => Published;

    public void Setup(IGraphBuilder graph, ViewContext view) => _setup(graph, view);
}

/// <summary>
/// Unified WebGPU instanced UI renderer and its <c>icicle.ui.render</c> Render Feature: one instance stream
/// per view in device pixels, rounded clips per instance, optional separate overlay publishing, and
/// dual-filter Kawase backdrop blur.
/// </summary>
public sealed class UiRenderer : IDisposable
{
    public const string PathId = "icicle.ui";
    public const string FeatureId = UiRenderFeature.FeatureId;

    /// <summary>Unified GPU UI Render Path used for both native-resolution 2D HUD and 3D world-space UI.</summary>
    public static RenderPath UiRenderPath { get; } = new(PathId, [FeatureId], Kind: RenderPathKind.Interface);

    // Colors arrive sRGB-encoded with straight alpha and blend premultiplied in that encoded space, so
    // the target is always an 8-bit unorm (non-sRGB) view.
    private const string UiShaderCode = """

struct UiUniforms {
  viewport: vec4f, // device width, device height, scale, 0
  text: vec4f, // gamma ratios of the glyph coverage correction
  backdrop: vec4f, // the blur snapshot's x, y, width, height in the view; zero size without one
}

struct UiInstance {
  a: vec4f,
  b: vec4f,
  c: vec4f,
  d: vec4f,
  e: vec4f,
  f: vec4f, // u32 bits: kind | flags << 8, clip, page
  g: vec4f,
  h: vec4f,
}

struct UiClip {
  rect: vec4f, // x0, y0, x1, y1
  radii: vec4f,
}

@group(0) @binding(0) var<uniform> u: UiUniforms;
@group(0) @binding(1) var<storage, read> instances: array<UiInstance>;
@group(0) @binding(2) var<storage, read> clips: array<UiClip>;
@group(0) @binding(3) var glyph_atlas: texture_2d_array<f32>;
@group(0) @binding(4) var linear_sampler: sampler;
@group(0) @binding(5) var nearest_sampler: sampler;
@group(0) @binding(6) var backdrop_tex: texture_2d<f32>;
// Per gradient stop: premultiplied color (Oklab or sRGB), then its offset in x.
@group(0) @binding(7) var<storage, read> stops: array<vec4f>;
@group(1) @binding(0) var image_tex: texture_2d<f32>;

const RECT = 0u;
const GLYPH = 1u;
const IMAGE = 2u;
const SHADOW = 3u;
const SEGMENT = 4u;
const BEZIER = 5u;
const BACKDROP = 6u;

struct Varyings {
  @builtin(position) position: vec4f,
  @location(0) p: vec2f,
  @location(1) @interpolate(flat) idx: u32,
}

fn bounds(inst: UiInstance, kind: u32) -> vec4f {
  if (kind == SEGMENT) {
    let pad = inst.g.x * 0.5 + 1.0;
    return vec4f(min(inst.a.xy, inst.a.zw) - pad, max(inst.a.xy, inst.a.zw) + pad);
  }
  if (kind == BEZIER) {
    let pad = inst.g.x * 0.5 + 1.0;
    return vec4f(
      min(min(inst.a.xy, inst.a.zw), inst.b.xy) - pad,
      max(max(inst.a.xy, inst.a.zw), inst.b.xy) + pad,
    );
  }
  if (kind == SHADOW) {
    return vec4f(inst.d.xy, inst.d.xy + inst.d.zw);
  }
  return vec4f(inst.a.xy, inst.a.xy + inst.a.zw);
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  var corners = array<vec2f, 6>(
    vec2f(0.0, 0.0),
    vec2f(1.0, 0.0),
    vec2f(0.0, 1.0),
    vec2f(0.0, 1.0),
    vec2f(1.0, 0.0),
    vec2f(1.0, 1.0),
  );
  let inst = instances[i];
  let f = bitcast<vec4u>(inst.f);
  var box = bounds(inst, f.x & 0xffu);
  // Cut the quad to the clip so clipped-away pixels never rasterize.
  if (f.y != 0u) {
    let clip = clips[f.y].rect;
    box = vec4f(max(box.xy, clip.xy), min(box.zw, clip.zw));
  }
  box = vec4f(box.xy, max(box.zw, box.xy));
  let p = mix(box.xy, box.zw, corners[v]);
  let ndc = vec2f(p.x / u.viewport.x * 2.0 - 1.0, 1.0 - p.y / u.viewport.y * 2.0);
  return Varyings(vec4f(ndc, 0.0, 1.0), p, i);
}

fn coverage(d: f32) -> f32 {
  return clamp(0.5 - d, 0.0, 1.0);
}

/** The radius of the corner of quadrant `rel` (relative to the box center): tl, tr, br, bl. */
fn corner_radius(rel: vec2f, r: vec4f) -> f32 {
  if (rel.x < 0.0) {
    return select(r.w, r.x, rel.y < 0.0);
  }
  return select(r.z, r.y, rel.y < 0.0);
}

/** Approximate distance from `q` to an ellipse with semi-axes `ab`, exact for circles. */
fn sd_ellipse(q: vec2f, ab: vec2f) -> f32 {
  let k0 = length(q / ab);
  let k1 = length(q / (ab * ab));
  return k0 * (k0 - 1.0) / k1;
}

/** Distance to a box of `half` size whose corner at `rel`'s quadrant is an ellipse of `axes`. */
fn sd_corner_box(rel: vec2f, half: vec2f, axes: vec2f) -> f32 {
  let q = abs(rel) - half + axes;
  if (q.x > 0.0 && q.y > 0.0 && axes.x > 0.0 && axes.y > 0.0) {
    return sd_ellipse(q, axes);
  }
  let e = abs(rel) - half;
  return length(max(e, vec2f(0.0))) + min(max(e.x, e.y), 0.0);
}

fn sd_rounded_box(p: vec2f, box: vec4f, radii: vec4f) -> f32 {
  let half = box.zw * 0.5;
  let rel = p - box.xy - half;
  return sd_corner_box(rel, half, vec2f(corner_radius(rel, radii)));
}

/** Distance to the inside edge of a border of side widths `w` (top, right, bottom, left). */
fn sd_border_inner(p: vec2f, box: vec4f, radii: vec4f, w: vec4f) -> f32 {
  let lo = box.xy + w.wx;
  let hi = box.xy + box.zw - w.yz;
  let half = (hi - lo) * 0.5;
  if (half.x <= 0.0 || half.y <= 0.0) {
    return 1e6;
  }
  let rel = p - lo - half;
  let r = corner_radius(rel, radii);
  let side = vec2f(select(w.y, w.w, rel.x < 0.0), select(w.z, w.x, rel.y < 0.0));
  return sd_corner_box(rel, half, max(vec2f(r) - side, vec2f(0.0)));
}

fn sd_segment(p: vec2f, a: vec2f, b: vec2f) -> f32 {
  let pa = p - a;
  let ba = b - a;
  let h = clamp(dot(pa, ba) / max(dot(ba, ba), 1e-6), 0.0, 1.0);
  return length(pa - ba * h);
}

/** Distance to the segment a-b drawn `width` wide with flat ends. */
fn sd_flat_segment(p: vec2f, a: vec2f, b: vec2f, width: f32) -> f32 {
  let ba = b - a;
  let len = max(length(ba), 1e-6);
  let dir = ba / len;
  let rel = p - a;
  let along = dot(rel, dir);
  let across = abs(dir.x * rel.y - dir.y * rel.x);
  let q = vec2f(abs(along - len * 0.5) - len * 0.5, across - width * 0.5);
  return length(max(q, vec2f(0.0))) + min(max(q.x, q.y), 0.0);
}

fn dot2(v: vec2f) -> f32 {
  return dot(v, v);
}

/** Exact distance to the quadratic Bezier a-b-c (Inigo Quilez). */
fn sd_bezier(p: vec2f, a: vec2f, b: vec2f, c: vec2f) -> f32 {
  let ab = b - a;
  let curve = a - 2.0 * b + c;
  if (dot(curve, curve) < 1e-6) {
    return sd_segment(p, a, c);
  }
  let twice = ab * 2.0;
  let d = a - p;
  let kk = 1.0 / dot(curve, curve);
  let kx = kk * dot(ab, curve);
  let ky = kk * (2.0 * dot(ab, ab) + dot(d, curve)) / 3.0;
  let kz = kk * dot(d, ab);
  let pp = ky - kx * kx;
  let p3 = pp * pp * pp;
  let q = kx * (2.0 * kx * kx - 3.0 * ky) + kz;
  var h = q * q + 4.0 * p3;
  if (h >= 0.0) {
    h = sqrt(h);
    let x = (vec2f(h, -h) - q) * 0.5;
    let uv = sign(x) * pow(abs(x), vec2f(1.0 / 3.0));
    let t = clamp(uv.x + uv.y - kx, 0.0, 1.0);
    return sqrt(dot2(d + (twice + curve * t) * t));
  }
  let z = sqrt(-pp);
  let v = acos(q / (pp * z * 2.0)) / 3.0;
  let m = cos(v);
  let n = sin(v) * 1.732050808;
  let t = clamp(vec3f(m + m, -n - m, n - m) * z - kx, vec3f(0.0), vec3f(1.0));
  return sqrt(min(dot2(d + (twice + curve * t.x) * t.x), dot2(d + (twice + curve * t.y) * t.y)));
}

/** erf(x) within about 1e-4, without a loop or branch. */
fn erf7(v: f32) -> f32 {
  let x = v * 1.1283791671;
  let xx = x * x;
  let y = x + (0.24295 + (0.03395 + 0.0104 * xx) * xx) * (x * xx);
  return y / sqrt(1.0 + y * y);
}

/**
 * Coverage of the rounded `box` blurred by a Gaussian of `sigma`, in closed form (Raph Levien):
 * a superellipse distance through an erf profile, with the corner of `p`'s quadrant.
 */
fn blurred_rounded_box(p: vec2f, box: vec4f, radii: vec4f, sigma: f32) -> f32 {
  if (sigma < 0.25) {
    return coverage(sd_rounded_box(p, box, radii));
  }
  let rel = p - box.xy - box.zw * 0.5;
  let r = corner_radius(rel, radii);
  let s = sigma * 1.41421356;
  let min_edge = min(box.z, box.w);
  let r_max = 0.5 * min_edge;
  let r0 = min(length(vec2f(r, 1.15 * s)), r_max);
  let r1 = min(length(vec2f(r, 2.0 * s)), r_max);
  let exponent = 2.0 * r1 / max(r0, 1e-4);
  // Pull in the long side, which a superellipse leaves too eccentric.
  let edge = 0.5 * box.zw / s;
  let delta = 1.25 * s * (exp(-edge.x * edge.x) - exp(-edge.y * edge.y));
  let size = box.zw + vec2f(min(delta, 0.0), -max(delta, 0.0));
  let scale = 0.5 * erf7(0.5 * (max(size.x, size.y) - 0.5 * r) / s);
  let d = abs(rel) - 0.5 * size + r1;
  let q = pow(max(d, vec2f(1e-4)), vec2f(exponent));
  let dist = pow(q.x + q.y, 1.0 / exponent) + min(max(d.x, d.y), 0.0) - r1;
  return scale * (erf7((min_edge + dist) / s) - erf7(dist / s));
}

/** Triangular noise of plus or minus one 8-bit step, fixed per device pixel. */
fn dither(p: vec2f) -> f32 {
  var v = vec2u(p) * 1664525u + 1013904223u;
  v.x += v.y * 1664525u;
  v.y += v.x * 1664525u;
  v = v ^ (v >> vec2u(16u));
  v.x += v.y * 1664525u;
  v.y += v.x * 1664525u;
  v = v ^ (v >> vec2u(16u));
  let n = vec2f(v >> vec2u(8u)) / 16777216.0;
  return (n.x + n.y - 1.0) / 255.0;
}

/** Maps a device offset along a nine-slice axis to a fraction of the source texels. */
fn nine_slice(coord: f32, size: f32, src_a: f32, src_b: f32, src_len: f32, scale: f32) -> f32 {
  let dst_a = src_a * scale;
  let dst_b = src_b * scale;
  if (coord < dst_a) {
    return coord / scale / src_len;
  }
  if (coord > size - dst_b) {
    return (src_len - (size - coord) / scale) / src_len;
  }
  let t = (coord - dst_a) / max(size - dst_a - dst_b, 1e-4);
  return (src_a + t * max(src_len - src_a - src_b, 0.0)) / src_len;
}

// Contrast and gamma correction adapted from https://github.com/microsoft/terminal/blob/1283c0f5b99a2961673249fa77c6b986efb5086c/src/renderer/atlas/dwrite.hlsl
// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.
fn color_brightness(color: vec3f) -> f32 {
  // REC. 601 luminance coefficients for perceived brightness
  return dot(color, vec3f(0.30, 0.59, 0.11));
}

fn light_on_dark_contrast(enhanced_contrast: f32, color: vec3f) -> f32 {
  let brightness = color_brightness(color);
  let multiplier = saturate(4.0 * (0.75 - brightness));
  return enhanced_contrast * multiplier;
}

fn enhance_contrast(alpha: f32, k: f32) -> f32 {
  return alpha * (k + 1.0) / (alpha * k + 1.0);
}

fn apply_alpha_correction(a: f32, b: f32, g: vec4f) -> f32 {
  let brightness_adjustment = g.x * b + g.y;
  let correction = brightness_adjustment * a + (g.z * b + g.w);
  return a + a * (1.0 - a) * correction;
}

fn apply_contrast_and_gamma_correction(sample: f32, color: vec3f, enhanced_contrast_factor: f32, gamma_ratios: vec4f) -> f32 {
  let enhanced_contrast = light_on_dark_contrast(enhanced_contrast_factor, color);
  let brightness = color_brightness(color);
  let contrasted = enhance_contrast(sample, enhanced_contrast);
  return apply_alpha_correction(contrasted, brightness, gamma_ratios);
}

const GRAYSCALE_ENHANCED_CONTRAST = 1.0;

fn premultiply(c: vec4f) -> vec4f {
  return vec4f(c.rgb * c.a, c.a);
}

fn encode_srgb(c: vec3f) -> vec3f {
  let x = clamp(c, vec3f(0.0), vec3f(1.0));
  return select(1.055 * pow(x, vec3f(1.0 / 2.4)) - 0.055, 12.92 * x, x <= vec3f(0.0031308));
}

/** Oklab to sRGB-encoded color (Ottosson). */
fn oklab_to_srgb(lab: vec3f) -> vec3f {
  let l = lab.x + 0.3963377774 * lab.y + 0.2158037573 * lab.z;
  let m = lab.x - 0.1055613458 * lab.y - 0.0638541728 * lab.z;
  let s = lab.x - 0.0894841775 * lab.y - 1.291485548 * lab.z;
  let lms = vec3f(l * l * l, m * m * m, s * s * s);
  return encode_srgb(vec3f(
    4.0767416621 * lms.x - 3.3077115913 * lms.y + 0.2309699292 * lms.z,
    -1.2684380046 * lms.x + 2.6097574011 * lms.y - 0.3413193965 * lms.z,
    -0.0041960863 * lms.x - 0.7034186147 * lms.y + 1.707614701 * lms.z,
  ));
}

/** A linear (fill mode 1) or radial (2) gradient's premultiplied sRGB-encoded color at `p`. */
fn gradient(inst: UiInstance, flags: u32, p: vec2f) -> vec4f {
  var t: f32;
  if ((flags & 3u) == 1u) {
    let d = inst.g.zw - inst.g.xy;
    t = dot(p - inst.g.xy, d) / max(dot(d, d), 1e-6);
  } else {
    t = length((p - inst.g.xy) / max(inst.g.zw, vec2f(1e-6)));
  }
  let f = bitcast<vec4u>(inst.f);
  var c = stops[f.z * 2u];
  for (var i = 1u; i < f.w; i++) {
    let lo = stops[(f.z + i - 1u) * 2u + 1u].x;
    let hi = stops[(f.z + i) * 2u + 1u].x;
    if (t > lo) {
      let k = select(clamp((t - lo) / (hi - lo), 0.0, 1.0), 1.0, hi - lo < 1e-6);
      c = mix(stops[(f.z + i - 1u) * 2u], stops[(f.z + i) * 2u], k);
    }
  }
  if (c.a <= 0.0) {
    return vec4f(0.0);
  }
  var rgb = c.rgb / c.a;
  if ((flags & 4u) == 0u) {
    rgb = oklab_to_srgb(rgb);
  }
  return vec4f(rgb * c.a, c.a);
}

fn shade(inst: UiInstance, kind: u32, flags: u32, p: vec2f) -> vec4f {
  switch (kind) {
    case RECT: {
      var fill = premultiply(inst.c);
      if ((flags & 3u) != 0u) {
        fill = gradient(inst, flags, p);
      }
      let r = max(max(inst.b.x, inst.b.y), max(inst.b.z, inst.b.w));
      let w = inst.e;
      let lo = inst.a.xy + w.wx + r + 1.0;
      let hi = inst.a.xy + inst.a.zw - w.yz - r - 1.0;
      if (all(p > lo) && all(p < hi)) {
        return fill;
      }
      let outer = coverage(sd_rounded_box(p, inst.a, inst.b));
      if (any(w > vec4f(0.0)) && inst.d.a > 0.0 && outer > 0.0) {
        let ring = clamp(outer - coverage(sd_border_inner(p, inst.a, inst.b, w)), 0.0, 1.0);
        let t = ring / outer;
        return (premultiply(inst.d) * t + fill * (1.0 - inst.d.a * t)) * outer;
      }
      return fill * outer;
    }
    case GLYPH: {
      // Quads sit on whole device pixels, so each pixel reads its own texel.
      let texel = min(vec2i(inst.g.xy + floor(p - inst.a.xy)), vec2i(inst.g.zw) - 1);
      let page = i32(bitcast<vec4u>(inst.f).z);
      let sample = textureLoad(glyph_atlas, texel, page, 0).r;
      return premultiply(inst.c) * apply_contrast_and_gamma_correction(sample, inst.c.rgb, GRAYSCALE_ENHANCED_CONTRAST, u.text);
    }
    case IMAGE: {
      var t = (p - inst.a.xy) / inst.a.zw;
      if ((flags & 4u) != 0u) {
        let rel = p - inst.a.xy;
        t = vec2f(
          nine_slice(rel.x, inst.a.z, inst.e.w, inst.e.y, inst.h.x, u.viewport.z),
          nine_slice(rel.y, inst.a.w, inst.e.x, inst.e.z, inst.h.y, u.viewport.z),
        );
      }
      let uv = mix(inst.g.xy, inst.g.zw, t);
      var texel: vec4f;
      if ((flags & 1u) != 0u) {
        texel = textureSampleLevel(image_tex, nearest_sampler, uv, 0.0);
      } else {
        texel = textureSampleLevel(image_tex, linear_sampler, uv, 0.0);
      }
      if ((flags & 2u) != 0u) {
        texel.a = 1.0;
      }
      let src = premultiply(texel);
      let tinted = vec4f(src.rgb * inst.c.rgb, src.a) * inst.c.a;
      return tinted * coverage(sd_rounded_box(p, inst.a, inst.b));
    }
    case SHADOW: {
      let sigma = inst.h.x;
      var alpha: f32;
      if ((flags & 1u) != 0u) {
        alpha = (1.0 - blurred_rounded_box(p, inst.e, inst.g, sigma)) * coverage(sd_rounded_box(p, inst.a, inst.b));
      } else {
        alpha = blurred_rounded_box(p, inst.a, inst.b, sigma) * (1.0 - coverage(sd_rounded_box(p, inst.e, inst.g)));
      }
      return premultiply(inst.c) * clamp(alpha, 0.0, 1.0);
    }
    case SEGMENT: {
      var d: f32;
      if ((flags & 1u) != 0u) {
        d = sd_segment(p, inst.a.xy, inst.a.zw) - inst.g.x * 0.5;
      } else {
        d = sd_flat_segment(p, inst.a.xy, inst.a.zw, inst.g.x);
      }
      return premultiply(inst.c) * coverage(d);
    }
    case BEZIER: {
      let d = sd_bezier(p, inst.a.xy, inst.b.xy, inst.a.zw) - inst.g.x * 0.5;
      return premultiply(inst.c) * coverage(d);
    }
    case BACKDROP: {
      let area = u.backdrop;
      if (area.z <= 0.0) {
        return vec4f(0.0);
      }
      let uv = clamp((p - area.xy) / area.zw, vec2f(0.0), vec2f(1.0));
      let behind = textureSampleLevel(backdrop_tex, linear_sampler, uv, 0.0).rgb;
      return vec4f(behind, 1.0) * inst.c.a * coverage(sd_rounded_box(p, inst.a, inst.b));
    }
    default: {
      return vec4f(0.0);
    }
  }
}

@fragment fn fs(in: Varyings) -> @location(0) vec4f {
  let inst = instances[in.idx];
  let f = bitcast<vec4u>(inst.f);
  let kind = f.x & 0xffu;
  let flags = f.x >> 8u;
  var color = shade(inst, kind, flags, in.p);
  if (f.y != 0u) {
    let clip = clips[f.y];
    if (any(clip.radii > vec4f(0.0))) {
      color *= coverage(sd_rounded_box(in.p, vec4f(clip.rect.xy, clip.rect.zw - clip.rect.xy), clip.radii));
    }
  }
  if (color.a <= 0.0) {
    discard;
  }
  // Gradients and shadows get noise on the encoded value, fading out where they are transparent.
  if (kind == SHADOW || (kind == RECT && (flags & 8u) != 0u)) {
    color = vec4f(color.rgb + dither(in.position.xy) * min(color.a * 255.0, 1.0), color.a);
  }
  return color;
}

""";

    // Dual-filter blur (Bjorge): each down pass halves the image with a 5-tap kernel, each up pass
    // doubles it back with an 8-tap one.
    private const string UiBlurShaderCode = """

@group(0) @binding(0) var src_tex: texture_2d<f32>;
@group(0) @binding(1) var blur_sampler: sampler;

fn tap(uv: vec2f) -> vec4f {
  return textureSampleLevel(src_tex, blur_sampler, uv, 0.0);
}

@fragment fn down(in: Fullscreen) -> @location(0) vec4f {
  let h = 0.5 / vec2f(textureDimensions(src_tex));
  let sum = tap(in.uv) * 4.0 + tap(in.uv - h) + tap(in.uv + h) + tap(in.uv + vec2f(h.x, -h.y)) +
    tap(in.uv - vec2f(h.x, -h.y));
  return vec4f(sum.rgb / 8.0, 1.0);
}

@fragment fn up(in: Fullscreen) -> @location(0) vec4f {
  let h = 0.5 / vec2f(textureDimensions(src_tex));
  var sum = tap(in.uv + vec2f(-h.x * 2.0, 0.0)) + tap(in.uv + vec2f(h.x * 2.0, 0.0));
  sum += tap(in.uv + vec2f(0.0, h.y * 2.0)) + tap(in.uv + vec2f(0.0, -h.y * 2.0));
  sum += (tap(in.uv + vec2f(-h.x, h.y)) + tap(in.uv + h) + tap(in.uv + vec2f(h.x, -h.y)) + tap(in.uv - h)) * 2.0;
  return vec4f(sum.rgb / 12.0, 1.0);
}
""" + FullscreenPass.VertexShader;

    private const string CompositeOverlayCode = """

@group(0) @binding(0) var overlay_tex: texture_2d<f32>;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  return textureLoad(overlay_tex, vec2u(in.uv * vec2f(textureDimensions(overlay_tex))), 0);
}
""" + FullscreenPass.VertexShader;

    public static ShaderSource UiShader { get; } = ShaderSource.RawShader("icicle.ui.render", UiShaderCode);
    public static ShaderSource BackdropBlurShader { get; } = ShaderSource.RawShader("icicle.ui.backdropBlur", UiBlurShaderCode);
    public static ShaderSource CompositeOverlayShader { get; } = ShaderSource.RawShader("icicle.ui.composite", CompositeOverlayCode);

    // Windows Terminal's gamma-incorrect target ratios at gamma 1.8, normalized as its dwrite.cpp does.
    // Copyright (c) Microsoft Corporation. Licensed under the MIT license.
    private const double Norm13 = (0x10000 / (255.0 * 255.0)) * 4.0;
    private const double Norm24 = (0x100 / 255.0) * 4.0;
    private static readonly float[] GammaRatios =
    [
        (float)((0.1469 / 4.0) * Norm13),
        (float)((-0.8911 / 4.0) * Norm24),
        (float)((1.4644 / 4.0) * Norm13),
        (float)((-0.3234 / 4.0) * Norm24),
    ];

    private const GpuTextureFormat BlurFormat = GpuTextureFormat.Rgba8Unorm;

    private static readonly GpuBlendComponent PremulOver = new(
        GpuBlendOperation.Add,
        GpuBlendFactor.One,
        GpuBlendFactor.OneMinusSrcAlpha);

    private static readonly GpuBlendState PremulOverBlend = new()
    {
        Color = PremulOver,
        Alpha = PremulOver,
    };

    private enum BufferSlot : byte
    {
        Instances,
        Clips,
        Stops,
    }

    private readonly record struct DrawBatch(uint First, uint Count, IGpuTexture? Texture);

    private sealed class CachedViewGroup(int generation, IGpuTexture glyphs, IGpuTextureView glyphView, IGpuBindGroup group)
    {
        public int Generation { get; } = generation;
        public IGpuTexture Glyphs { get; } = glyphs;
        public IGpuBindGroup Group { get; } = group;

        public void Dispose()
        {
            Group.Dispose();
            glyphView.Dispose();
        }
    }

    // The white fallback group borrows the shared white view, so View is null for it.
    private sealed class ImageGroupEntry(IGpuTextureView? view, IGpuBindGroup group)
    {
        public IGpuBindGroup Group { get; } = group;
        public bool Drawn { get; set; } = true;

        public void Dispose()
        {
            Group.Dispose();
            view?.Dispose();
        }
    }

    private sealed class ViewBuffers(
        IGpuBuffer uniforms,
        IGpuBuffer instances,
        IGpuBuffer clips,
        IGpuBuffer stops)
    {
        public UiInstanceList List { get; } = new();
        public IGpuBuffer Uniforms { get; } = uniforms;
        public IGpuBuffer Instances { get; set; } = instances;
        public IGpuBuffer Clips { get; set; } = clips;
        public IGpuBuffer Stops { get; set; } = stops;
        public bool Drawn { get; set; }
        public int Generation { get; set; }
        public float[] Uploaded = [];
        public int UploadedLength;
        public float[] UploadedClips = [];
        public int UploadedClipsLength;
        public float[] UploadedStops = [];
        public int UploadedStopsLength;
        public CachedViewGroup? Group { get; set; }
    }

    private readonly GpuSession _session;
    private readonly IGpuDevice _device;
    private readonly GlyphAtlas _atlas;
    private readonly Func<CameraView, UiSurface?> _surfaceFor;
    private readonly Func<double?>? _time;
    private readonly Action? _onAnimating;
    private readonly UiImageCache _images;
    private readonly HashSet<string> _seenThisFrame = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ViewBuffers> _perView = new(StringComparer.Ordinal);
    private readonly Dictionary<IGpuTexture, ImageGroupEntry> _imageGroups = new(ReferenceEqualityComparer.Instance);

    private readonly IGpuSampler _sampler;
    private readonly IGpuSampler _nearestSampler;
    private readonly IGpuTexture _whiteTex;
    private readonly IGpuTextureView _whiteView;
    private readonly IGpuBindGroupLayout _bindGroupLayout;
    private readonly IGpuBindGroupLayout _imageLayout;
    private readonly IGpuPipelineLayout _pipelineLayout;
    private readonly IGpuBindGroupLayout _blurBindGroupLayout;
    private readonly IGpuPipelineLayout _blurPipelineLayout;
    private readonly CachedPipeline<IGpuRenderPipeline> _blurDown;
    private readonly CachedPipeline<IGpuRenderPipeline> _blurUp;
    private bool _disposed;

    public UiRenderFeature Feature { get; }

    public UiRenderer(UiRendererOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Session);
        ArgumentNullException.ThrowIfNull(options.Atlas);
        ArgumentNullException.ThrowIfNull(options.SurfaceFor);

        _session = options.Session;
        _device = options.Session.Device;
        _atlas = options.Atlas;
        _surfaceFor = options.SurfaceFor;
        _time = options.Time;
        _onAnimating = options.OnAnimating;
        _images = new UiImageCache(_device, options.WindowTextures);

        _sampler = CreateClampSampler(GpuFilterMode.Linear, "icicle.ui.sampler");
        _nearestSampler = CreateClampSampler(GpuFilterMode.Nearest, "icicle.ui.nearestSampler");

        _whiteTex = _device.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.ui.white",
            Size = new GpuExtent3D(1, 1, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
        });
        _device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo { Texture = _whiteTex },
            [255, 255, 255, 255],
            new GpuTexelCopyBufferLayout { BytesPerRow = 4 },
            new GpuExtent3D(1, 1, 1));
        _whiteView = _whiteTex.CreateView();

        _bindGroupLayout = _device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.ui.layout",
            Entries =
            [
                new GpuBindGroupLayoutEntry
                {
                    Binding = 0,
                    Visibility = GpuShaderStage.Vertex | GpuShaderStage.Fragment,
                    Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform },
                },
                new GpuBindGroupLayoutEntry
                {
                    Binding = 1,
                    Visibility = GpuShaderStage.Vertex | GpuShaderStage.Fragment,
                    Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage },
                },
                new GpuBindGroupLayoutEntry
                {
                    Binding = 2,
                    Visibility = GpuShaderStage.Vertex | GpuShaderStage.Fragment,
                    Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage },
                },
                new GpuBindGroupLayoutEntry
                {
                    Binding = 3,
                    Visibility = GpuShaderStage.Fragment,
                    Texture = new GpuTextureBindingLayout
                    {
                        SampleType = GpuTextureSampleType.Float,
                        ViewDimension = GpuTextureViewDimension.D2Array,
                    },
                },
                new GpuBindGroupLayoutEntry
                {
                    Binding = 4,
                    Visibility = GpuShaderStage.Fragment,
                    Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering },
                },
                new GpuBindGroupLayoutEntry
                {
                    Binding = 5,
                    Visibility = GpuShaderStage.Fragment,
                    Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering },
                },
                new GpuBindGroupLayoutEntry
                {
                    Binding = 6,
                    Visibility = GpuShaderStage.Fragment,
                    Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float },
                },
                new GpuBindGroupLayoutEntry
                {
                    Binding = 7,
                    Visibility = GpuShaderStage.Fragment,
                    Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage },
                },
            ],
        });

        _imageLayout = _device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.ui.imageLayout",
            Entries =
            [
                new GpuBindGroupLayoutEntry
                {
                    Binding = 0,
                    Visibility = GpuShaderStage.Fragment,
                    Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float },
                },
            ],
        });

        _pipelineLayout = _device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.ui.pipelineLayout",
            BindGroupLayouts = [_bindGroupLayout, _imageLayout],
        });

        _blurBindGroupLayout = _device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.ui.blurLayout",
            Entries =
            [
                new GpuBindGroupLayoutEntry
                {
                    Binding = 0,
                    Visibility = GpuShaderStage.Fragment,
                    Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float },
                },
                new GpuBindGroupLayoutEntry
                {
                    Binding = 1,
                    Visibility = GpuShaderStage.Fragment,
                    Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering },
                },
            ],
        });

        _blurPipelineLayout = _device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.ui.blurPipelineLayout",
            BindGroupLayouts = [_blurBindGroupLayout],
        });

        _blurDown = BlurPipeline("down");
        _blurUp = BlurPipeline("up");

        Feature = new UiRenderFeature(Setup);
    }

    public static UiRenderer Create(UiRendererOptions options) => new(options);

    public void Destroy()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (var id in _perView.Keys.ToArray())
        {
            Release(id);
        }
        foreach (var entry in _imageGroups.Values)
        {
            entry.Dispose();
        }
        _imageGroups.Clear();
        _whiteView.Dispose();
        _whiteTex.Destroy();
        _whiteTex.Dispose();
        _images.Dispose();
        _sampler.Dispose();
        _nearestSampler.Dispose();
        _pipelineLayout.Dispose();
        _bindGroupLayout.Dispose();
        _imageLayout.Dispose();
        _blurPipelineLayout.Dispose();
        _blurBindGroupLayout.Dispose();
    }

    public void Dispose() => Destroy();

    private IGpuSampler CreateClampSampler(GpuFilterMode filter, string label) =>
        _device.CreateSampler(new GpuSamplerDescriptor
        {
            Label = label,
            MagFilter = filter,
            MinFilter = filter,
            AddressModeU = GpuAddressMode.ClampToEdge,
            AddressModeV = GpuAddressMode.ClampToEdge,
        });

    private IGpuBindGroup ImageGroup(IGpuTexture? texture)
    {
        var key = texture ?? _whiteTex;
        if (!_imageGroups.TryGetValue(key, out var entry))
        {
            var view = ReferenceEquals(key, _whiteTex) ? null : key.CreateView();
            entry = new ImageGroupEntry(view, _device.CreateBindGroup(new GpuBindGroupDescriptor
            {
                Layout = _imageLayout,
                Entries = [GpuBindGroupEntry.FromTextureView(0, view ?? _whiteView)],
            }));
            _imageGroups[key] = entry;
        }
        entry.Drawn = true;
        return entry.Group;
    }

    private CachedPipeline<IGpuRenderPipeline> UiPipelineFor(GpuTextureFormat format)
    {
        var label = $"icicle.ui.render/{format.ToWebGpuString()}";
        return _session.Pipelines.Render(
            label,
            new RenderPipelineRequest(
                static () => UiShader,
                new RenderPipelineState
                {
                    Label = label,
                    Layout = _pipelineLayout,
                    Vertex = new VertexStageState { EntryPoint = "vs" },
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets = [new GpuColorTargetState { Format = format, Blend = PremulOverBlend }],
                    },
                }));
    }

    private CachedPipeline<IGpuRenderPipeline> BlurPipeline(string entryPoint)
    {
        var label = $"icicle.ui.blur/{entryPoint}";
        return _session.Pipelines.Render(
            label,
            new RenderPipelineRequest(
                static () => BackdropBlurShader,
                new RenderPipelineState
                {
                    Label = label,
                    Layout = _blurPipelineLayout,
                    Vertex = new VertexStageState { EntryPoint = "vs" },
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = entryPoint,
                        Targets = [new GpuColorTargetState { Format = BlurFormat }],
                    },
                }));
    }

    private IGpuBuffer CreateStorageBuffer(string label, ulong size) =>
        _device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = label,
            Size = size,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
        });

    private ViewBuffers BuffersFor(string id)
    {
        if (!_perView.TryGetValue(id, out var buffers))
        {
            buffers = new ViewBuffers(
                _device.CreateBuffer(new GpuBufferDescriptor
                {
                    Label = "icicle.ui.uniforms",
                    Size = 48,
                    Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
                }),
                CreateStorageBuffer("icicle.ui.instances", 4096),
                CreateStorageBuffer("icicle.ui.clips", 512),
                CreateStorageBuffer("icicle.ui.stops", 512));
            _perView[id] = buffers;
        }
        return buffers;
    }

    private void Release(string id)
    {
        if (!_perView.Remove(id, out var buffers))
        {
            return;
        }
        foreach (var buffer in new[] { buffers.Uniforms, buffers.Instances, buffers.Clips, buffers.Stops })
        {
            buffer.Destroy();
            buffer.Dispose();
        }
        buffers.Group?.Dispose();
    }

    // Ends a frame, releasing the buffers of the views that drew no UI in it and the image
    // bind groups of textures no batch drew (a replaced texture is never drawn again).
    private void EndFrame()
    {
        foreach (var (texture, entry) in _imageGroups)
        {
            if (!entry.Drawn)
            {
                entry.Dispose();
                _imageGroups.Remove(texture);
            }
            entry.Drawn = false;
        }
        _images.EndFrame();
        _atlas.NextFrame();
        _seenThisFrame.Clear();
        List<string>? unused = null;
        foreach (var (id, buffers) in _perView)
        {
            if (!buffers.Drawn)
            {
                unused ??= [];
                unused.Add(id);
            }
            buffers.Drawn = false;
        }
        if (unused is not null)
        {
            for (var i = 0; i < unused.Count; i++)
            {
                Release(unused[i]);
            }
        }
    }

    private void Fit(ViewBuffers buffers, BufferSlot slot, ulong bytes)
    {
        var old = slot switch
        {
            BufferSlot.Instances => buffers.Instances,
            BufferSlot.Clips => buffers.Clips,
            _ => buffers.Stops,
        };
        if (old.Size >= bytes)
        {
            return;
        }
        var size = old.Size;
        while (size < bytes)
        {
            size *= 2;
        }
        old.Destroy();
        old.Dispose();
        var label = slot switch
        {
            BufferSlot.Instances => "icicle.ui.instances",
            BufferSlot.Clips => "icicle.ui.clips",
            _ => "icicle.ui.stops",
        };
        var grown = CreateStorageBuffer(label, size);
        buffers.Generation++;
        switch (slot)
        {
            case BufferSlot.Instances:
                buffers.Instances = grown;
                buffers.UploadedLength = 0;
                break;
            case BufferSlot.Clips:
                buffers.Clips = grown;
                buffers.UploadedClipsLength = 0;
                break;
            default:
                buffers.Stops = grown;
                buffers.UploadedStopsLength = 0;
                break;
        }
    }

    private static bool SyncUploadBuffer(
        ReadOnlySpan<float> data,
        ref float[] uploaded,
        ref int uploadedLength,
        bool changed)
    {
        if (uploadedLength == data.Length)
        {
            if (!changed || MemoryMarshal.AsBytes(data).SequenceEqual(MemoryMarshal.AsBytes(uploaded.AsSpan(0, uploadedLength))))
            {
                return false;
            }
        }
        else
        {
            if (uploaded.Length < data.Length)
            {
                var cap = uploaded.Length == 0 ? 64 : uploaded.Length;
                while (cap < data.Length)
                {
                    cap = cap <= int.MaxValue / 2 ? cap * 2 : data.Length;
                }
                uploaded = new float[cap];
            }
            uploadedLength = data.Length;
        }
        data.CopyTo(uploaded);
        return true;
    }

    private void Setup(IGraphBuilder graph, ViewContext context)
    {
        if (!_seenThisFrame.Add(context.Id))
        {
            EndFrame();
            _seenThisFrame.Add(context.Id);
        }

        var view = CameraView.FromContext(context);
        var surface = _surfaceFor(view);
        if (surface is null)
        {
            return;
        }

        var (vx, vy, shownWidth, shownHeight) = view.Viewport;
        var (vw, vh) = view.LaidOutFor ?? (shownWidth, shownHeight);
        if (vw <= 0 || vh <= 0 || shownWidth <= 0 || shownHeight <= 0)
        {
            return;
        }

        var scale = surface.Tree.Scale;
        var buffers = BuffersFor(context.Id);
        buffers.Drawn = true;
        var list = buffers.List;

        UiColor? clearColor = view.ClearColor is { Length: >= 4 } cc
            ? new UiColor(cc[0], cc[1], cc[2], cc[3])
            : null;

        var painted = surface.Tree.Paint(list, new UiPaintTarget(
            Width: vw,
            Height: vh,
            Scale: scale,
            Atlas: _atlas,
            Surface: surface,
            Images: _images,
            Clear: clearColor,
            Time: _time?.Invoke()));
        var changed = painted.Changed;

        if (surface.Tree.Motion.Active || painted.Retry)
        {
            _onAnimating?.Invoke();
        }

        var wantSeparate = surface.SeparateOutput is not null || surface.PublishOverlay;
        var area = list.BackdropArea;
        // Without a copyable target (or drawing into a separate overlay, or in another size) backdrops show only their fill.
        UiBackdropCapture? capture = area is { } backdropArea &&
            !wantSeparate &&
            (vw, vh) == (shownWidth, shownHeight) &&
            (view.Target.Usage & GpuTextureUsage.CopySrc) != 0
            ? UiPaint.BackdropCapture(backdropArea, vw, vh)
            : null;
        UiBackdropCapture? snapshot = capture is { Rect: { Width: > 0.0, Height: > 0.0 } } validCap
            ? validCap
            : null;

        var instances = list.Instances;
        var clips = list.Clips;
        var stops = list.Stops;

        Fit(buffers, BufferSlot.Instances, (ulong)instances.Length * sizeof(float));
        Fit(buffers, BufferSlot.Clips, (ulong)clips.Length * sizeof(float));
        Fit(buffers, BufferSlot.Stops, (ulong)stops.Length * sizeof(float));

        var uploadInstances = SyncUploadBuffer(instances, ref buffers.Uploaded, ref buffers.UploadedLength, changed);
        var uploadClips = SyncUploadBuffer(clips, ref buffers.UploadedClips, ref buffers.UploadedClipsLength, changed);
        var uploadStops = SyncUploadBuffer(stops, ref buffers.UploadedStops, ref buffers.UploadedStopsLength, changed);

        var instancesToUpload = buffers.Uploaded;
        var instancesLen = buffers.UploadedLength;
        var clipsToUpload = buffers.UploadedClips;
        var clipsLen = buffers.UploadedClipsLength;
        var stopsToUpload = buffers.UploadedStops;
        var stopsLen = buffers.UploadedStopsLength;

        var uniformBuf = graph.ImportBuffer("uiUniform", buffers.Uniforms);
        var instanceBuf = graph.ImportBuffer("uiInstances", buffers.Instances);
        var clipBuf = graph.ImportBuffer("uiClips", buffers.Clips);
        var stopBuf = graph.ImportBuffer("uiStops", buffers.Stops);

        var rect = snapshot?.Rect ?? default;
        var uniformData = new float[]
        {
            vw,
            vh,
            (float)scale,
            0f,
            GammaRatios[0],
            GammaRatios[1],
            GammaRatios[2],
            GammaRatios[3],
            (float)rect.X,
            (float)rect.Y,
            (float)rect.Width,
            (float)rect.Height,
        };

        graph.CopyPass(
            "uiUpload",
            new PassDeclaration
            {
                Writes =
                [
                    GraphAccess.Write(uniformBuf, GraphBufferUsage.CopyDst),
                    GraphAccess.Write(instanceBuf, GraphBufferUsage.CopyDst),
                    GraphAccess.Write(clipBuf, GraphBufferUsage.CopyDst),
                    GraphAccess.Write(stopBuf, GraphBufferUsage.CopyDst),
                ],
            },
            (_, r) =>
            {
                _device.Queue.WriteBuffer(r.Buffer(uniformBuf), 0, MemoryMarshal.AsBytes(uniformData.AsSpan()));
                if (uploadInstances && instancesLen > 0)
                {
                    _device.Queue.WriteBuffer(r.Buffer(instanceBuf), 0, MemoryMarshal.AsBytes(instancesToUpload.AsSpan(0, instancesLen)));
                }
                if (uploadClips && clipsLen > 0)
                {
                    _device.Queue.WriteBuffer(r.Buffer(clipBuf), 0, MemoryMarshal.AsBytes(clipsToUpload.AsSpan(0, clipsLen)));
                }
                if (uploadStops && stopsLen > 0)
                {
                    _device.Queue.WriteBuffer(r.Buffer(stopBuf), 0, MemoryMarshal.AsBytes(stopsToUpload.AsSpan(0, stopsLen)));
                }
            });

        var targetFormat = view.Target.Format;
        var glyphs = _atlas.Sync(_device);
        var allBatches = new DrawBatch[list.Batches.Count];
        for (var i = 0; i < list.Batches.Count; i++)
        {
            var b = list.Batches[i];
            allBatches[i] = new DrawBatch((uint)b.First, (uint)b.Count, b.Texture);
        }

        void EncodeDraws(
            IGpuRenderPassEncoder pass,
            IPassResources resources,
            CachedPipeline<IGpuRenderPipeline> cached,
            (int X, int Y, int Width, int Height) place,
            GraphTexture? backdropHandle,
            DrawBatch[] batches)
        {
            var pipeline = cached.Pipeline;
            if (pipeline is null || batches.Length == 0)
            {
                return;
            }
            pass.SetViewport(place.X, place.Y, place.Width, place.Height, 0f, 1f);
            pass.SetPipeline(pipeline);
            IGpuBindGroup CreateGroup(IGpuTextureView glyphView, IGpuTextureView backdropView) =>
                _device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = _bindGroupLayout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, resources.Buffer(uniformBuf)),
                        GpuBindGroupEntry.FromBuffer(1, resources.Buffer(instanceBuf)),
                        GpuBindGroupEntry.FromBuffer(2, resources.Buffer(clipBuf)),
                        GpuBindGroupEntry.FromTextureView(3, glyphView),
                        GpuBindGroupEntry.FromSampler(4, _sampler),
                        GpuBindGroupEntry.FromSampler(5, _nearestSampler),
                        GpuBindGroupEntry.FromTextureView(6, backdropView),
                        GpuBindGroupEntry.FromBuffer(7, resources.Buffer(stopBuf)),
                    ],
                });
            var glyphViewDesc = new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array };
            if (backdropHandle.HasValue)
            {
                // A transient backdrop texture changes from frame to frame, so its bind group lives for one frame.
                pass.SetBindGroup(0, resources.TrackTransient(CreateGroup(
                    resources.TrackTransient(glyphs.CreateView(glyphViewDesc)),
                    resources.TrackTransient(resources.Texture(backdropHandle.Value).CreateView()))));
            }
            else
            {
                if (buffers.Group is null ||
                    buffers.Group.Generation != buffers.Generation ||
                    !ReferenceEquals(buffers.Group.Glyphs, glyphs))
                {
                    buffers.Group?.Dispose();
                    var glyphView = glyphs.CreateView(glyphViewDesc);
                    buffers.Group = new CachedViewGroup(buffers.Generation, glyphs, glyphView, CreateGroup(glyphView, _whiteView));
                }
                pass.SetBindGroup(0, buffers.Group.Group);
            }
            for (var i = 0; i < batches.Length; i++)
            {
                var batch = batches[i];
                pass.SetBindGroup(1, ImageGroup(batch.Texture));
                pass.Draw(6, batch.Count, 0, batch.First);
            }
        }

        GraphAccess[] uiReads =
        [
            GraphAccess.Read(uniformBuf, GraphBufferUsage.Uniform),
            GraphAccess.Read(instanceBuf, GraphBufferUsage.Storage),
            GraphAccess.Read(clipBuf, GraphBufferUsage.Storage),
            GraphAccess.Read(stopBuf, GraphBufferUsage.Storage),
        ];

        if (wantSeparate)
        {
            var overlayFormat = surface.SeparateOutput?.Format ?? targetFormat;
            var overlayPipe = UiPipelineFor(overlayFormat);
            var overlay = graph.CreateTexture("uiOverlay", new GraphTextureDescriptor
            {
                Format = overlayFormat,
                Size = [(uint)vw, (uint)vh],
                ClearColor = new GpuColor(0, 0, 0, 0),
            });
            graph.RasterPass(
                "uiOverlay",
                new RasterPassDeclaration { Color = [overlay], Reads = uiReads },
                (pass, resources) => EncodeDraws(pass, resources, overlayPipe, (0, 0, vw, vh), null, allBatches));

            if (surface.PublishOverlay)
            {
                graph.Publish(PublishedResources.UiOverlay, overlay);
            }

            if (surface.SeparateOutput is { } separateOutput)
            {
                var dst = graph.ImportTexture("uiSeparateOutput", separateOutput);
                graph.CopyPass(
                    "uiSeparateCopy",
                    new PassDeclaration
                    {
                        Reads = [GraphAccess.Read(overlay, GraphTextureUsage.CopySrc)],
                        Writes = [GraphAccess.Write(dst, GraphTextureUsage.CopyDst)],
                    },
                    (encoder, resources) =>
                    {
                        var srcTex = resources.Texture(overlay);
                        var dstTex = resources.Texture(dst);
                        encoder.CopyTextureToTexture(
                            new GpuTexelCopyTextureInfo { Texture = srcTex },
                            new GpuTexelCopyTextureInfo { Texture = dstTex },
                            new GpuExtent3D(Math.Min(srcTex.Width, dstTex.Width), Math.Min(srcTex.Height, dstTex.Height), 1));
                    });
                graph.Output(dst);
            }

            FullscreenPass.Add(graph, _session, new FullscreenPassSpec
            {
                Name = "uiComposite",
                Key = $"icicle.ui.composite/{targetFormat.ToWebGpuString()}",
                Shader = static () => CompositeOverlayShader,
                Fragment = new FragmentStageState
                {
                    EntryPoint = "fs",
                    Targets = [new GpuColorTargetState { Format = targetFormat, Blend = PremulOverBlend }],
                },
                Color = [context.Target],
                Viewport = view.Viewport,
                Bindings = new Dictionary<uint, PassBinding>
                {
                    [0] = GraphAccess.Read(overlay, GraphTextureUsage.Sampled),
                },
            });
            return;
        }

        var targetPipe = UiPipelineFor(targetFormat);
        if (snapshot is not { } snap || area is not { } activeArea)
        {
            graph.RasterPass(
                "uiDraw",
                new RasterPassDeclaration { Color = [context.Target], Reads = uiReads },
                (pass, resources) => EncodeDraws(pass, resources, targetPipe, view.Viewport, null, allBatches));
            return;
        }

        // Draw up to the first backdrop, snapshot and blur what is there, then draw the rest.
        var splitFirst = (uint)activeArea.First;
        var belowList = new List<DrawBatch>(allBatches.Length);
        var aboveList = new List<DrawBatch>(allBatches.Length);
        for (var i = 0; i < allBatches.Length; i++)
        {
            if (allBatches[i].First < splitFirst) belowList.Add(allBatches[i]);
            else aboveList.Add(allBatches[i]);
        }
        var below = belowList.ToArray();
        var above = aboveList.ToArray();

        graph.RasterPass(
            "uiDraw",
            new RasterPassDeclaration { Color = [context.Target], Reads = uiReads },
            (pass, resources) => EncodeDraws(pass, resources, targetPipe, view.Viewport, null, below));

        var cx = (int)snap.Rect.X;
        var cy = (int)snap.Rect.Y;
        var cw = (uint)snap.Rect.Width;
        var ch = (uint)snap.Rect.Height;
        var sizes = new (uint Width, uint Height)[snap.Levels + 1];
        for (var k = 0; k <= snap.Levels; k++)
        {
            var div = 1u << k;
            sizes[k] = (Math.Max(1u, (cw + div - 1u) / div), Math.Max(1u, (ch + div - 1u) / div));
        }

        var copied = graph.CreateTexture("uiBackdropSrc", new GraphTextureDescriptor
        {
            Format = targetFormat,
            Size = [cw, ch],
        });
        graph.CopyPass(
            "uiBackdropCopy",
            new PassDeclaration
            {
                Reads = [GraphAccess.Read(context.Target, GraphTextureUsage.CopySrc)],
                Writes = [GraphAccess.Write(copied, GraphTextureUsage.CopyDst)],
            },
            (encoder, r) => encoder.CopyTextureToTexture(
                new GpuTexelCopyTextureInfo
                {
                    Texture = r.Texture(context.Target),
                    Origin = new GpuOrigin3D((uint)(vx + cx), (uint)(vy + cy), 0),
                },
                new GpuTexelCopyTextureInfo { Texture = r.Texture(copied) },
                new GpuExtent3D(cw, ch, 1)));

        GraphTexture BlurPass(
            string name,
            CachedPipeline<IGpuRenderPipeline> cached,
            GraphTexture src,
            (uint Width, uint Height) size)
        {
            var outTex = graph.CreateTexture(name, new GraphTextureDescriptor
            {
                Format = BlurFormat,
                Size = [size.Width, size.Height],
            });
            graph.RasterPass(
                name,
                new RasterPassDeclaration
                {
                    Color = [outTex],
                    Reads = [GraphAccess.Read(src, GraphTextureUsage.Sampled)],
                },
                (pass, r) =>
                {
                    var pipeline = cached.Pipeline;
                    if (pipeline is null)
                    {
                        return;
                    }
                    pass.SetPipeline(pipeline);
                    pass.SetBindGroup(
                        0,
                        r.TrackTransient(_device.CreateBindGroup(new GpuBindGroupDescriptor
                        {
                            Layout = _blurBindGroupLayout,
                            Entries =
                            [
                                GpuBindGroupEntry.FromTextureView(0, r.TrackTransient(r.Texture(src).CreateView())),
                                GpuBindGroupEntry.FromSampler(1, _sampler),
                            ],
                        })));
                    pass.Draw(3);
                });
            return outTex;
        }

        var blurred = copied;
        for (var k = 1; k <= snap.Levels; k++)
        {
            blurred = BlurPass($"uiBlurDown{k}", _blurDown, blurred, sizes[k]);
        }
        for (var k = snap.Levels - 1; k >= 0; k--)
        {
            blurred = BlurPass($"uiBlurUp{k}", _blurUp, blurred, sizes[k]);
        }
        var backdrop = blurred;

        GraphAccess[] overReads = [.. uiReads, GraphAccess.Read(backdrop, GraphTextureUsage.Sampled)];
        graph.RasterPass(
            "uiDrawOverBackdrop",
            new RasterPassDeclaration { Color = [context.Target], Reads = overReads },
            (pass, resources) => EncodeDraws(pass, resources, targetPipe, view.Viewport, backdrop, above));
    }
}
