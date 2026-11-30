import type { Optional, WindowTextures } from "@icicle-engine/core";
import type {
  GpuSession,
  GraphTexture,
  PassResources,
  RenderFeature,
  RenderPath,
  ShaderSource,
  ViewContext,
} from "@icicle-engine/gpu";
import type { CameraView } from "@icicle-engine/render";
import type { UiInteractionController } from "./interaction.ts";
import { backdropCapture, UiInstanceList } from "./paint.ts";
import type { GlyphAtlas } from "./text/glyph-atlas.ts";
import { UiImageCache } from "./ui-image.ts";
import type { UiTree } from "./ui-tree.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** Optional separate offscreen UI overlay texture rendered at display resolution. */
    "icicle.uiOverlay": GraphTexture;
  }
}

/** Unified GPU UI Render Path used for both native-resolution 2D HUD and 3D world-space UI. */
export const uiRenderPath: RenderPath = {
  id: "icicle.ui",
  features: ["icicle.ui.render"],
};

/** One UI surface bound to a window or offscreen image camera. */
export interface UiSurface {
  readonly tree: UiTree;
  readonly controller?: Optional<UiInteractionController>;
  /**
   * Optional separate offscreen UI texture (`rgba8unorm`, `COPY_DST | TEXTURE_BINDING`) that
   * receives a clean copy of the rendered UI without the underlying 3D scene.
   */
  readonly separateOutput?: Optional<GPUTexture>;
  /** Publishes `icicle.uiOverlay` in the RenderGraph when true. */
  readonly publishOverlay?: Optional<boolean>;
}

export interface UiRendererOptions {
  readonly session: GpuSession;
  readonly views: { readonly views: readonly CameraView[] };
  readonly atlas: GlyphAtlas;
  /** Resolves the `UiSurface` to draw for `view`; returning undefined draws nothing for that view. */
  readonly surfaceFor: (view: CameraView) => Optional<UiSurface>;
  /** Where image sources' `windowTexture` is looked up; without it they show only the background. */
  readonly windowTextures?: Optional<WindowTextures>;
  /** The frame clock in seconds transitions advance by; without it they land at once. */
  readonly time?: Optional<() => Optional<number>>;
  /** Called after a frame whose UI is still animating, to have the next frame drawn. */
  readonly onAnimating?: Optional<() => void>;
}

export interface UiRenderer {
  readonly atlas: GlyphAtlas;
  readonly feature: RenderFeature;
  destroy(): void;
}

// Colors arrive sRGB-encoded with straight alpha and blend premultiplied in that encoded space, so
// the target is always an 8-bit unorm (non-sRGB) view.
const uiShaderCode = /* wgsl */ `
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

/** The radius of the corner of quadrant \`rel\` (relative to the box center): tl, tr, br, bl. */
fn corner_radius(rel: vec2f, r: vec4f) -> f32 {
  if (rel.x < 0.0) {
    return select(r.w, r.x, rel.y < 0.0);
  }
  return select(r.z, r.y, rel.y < 0.0);
}

/** Approximate distance from \`q\` to an ellipse with semi-axes \`ab\`, exact for circles. */
fn sd_ellipse(q: vec2f, ab: vec2f) -> f32 {
  let k0 = length(q / ab);
  let k1 = length(q / (ab * ab));
  return k0 * (k0 - 1.0) / k1;
}

/** Distance to a box of \`half\` size whose corner at \`rel\`'s quadrant is an ellipse of \`axes\`. */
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

/** Distance to the inside edge of a border of side widths \`w\` (top, right, bottom, left). */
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

/** Distance to the segment a-b drawn \`width\` wide with flat ends. */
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
 * Coverage of the rounded \`box\` blurred by a Gaussian of \`sigma\`, in closed form (Raph Levien):
 * a superellipse distance through an erf profile, with the corner of \`p\`'s quadrant.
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

/** A linear (fill mode 1) or radial (2) gradient's premultiplied sRGB-encoded color at \`p\`. */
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
`;

// Dual-filter blur (Bjorge): each down pass halves the image with a 5-tap kernel, each up pass
// doubles it back with an 8-tap one.
const uiBlurShaderCode = /* wgsl */ `
@group(0) @binding(0) var src_tex: texture_2d<f32>;
@group(0) @binding(1) var blur_sampler: sampler;

struct Out {
  @builtin(position) position: vec4f,
  @location(0) uv: vec2f,
}

@vertex fn vs(@builtin(vertex_index) v: u32) -> Out {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return Out(vec4f(p, 0.0, 1.0), vec2f(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5));
}

fn tap(uv: vec2f) -> vec4f {
  return textureSampleLevel(src_tex, blur_sampler, uv, 0.0);
}

@fragment fn down(in: Out) -> @location(0) vec4f {
  let h = 0.5 / vec2f(textureDimensions(src_tex));
  let sum = tap(in.uv) * 4.0 + tap(in.uv - h) + tap(in.uv + h) + tap(in.uv + vec2f(h.x, -h.y)) +
    tap(in.uv - vec2f(h.x, -h.y));
  return vec4f(sum.rgb / 8.0, 1.0);
}

@fragment fn up(in: Out) -> @location(0) vec4f {
  let h = 0.5 / vec2f(textureDimensions(src_tex));
  var sum = tap(in.uv + vec2f(-h.x * 2.0, 0.0)) + tap(in.uv + vec2f(h.x * 2.0, 0.0));
  sum += tap(in.uv + vec2f(0.0, h.y * 2.0)) + tap(in.uv + vec2f(0.0, -h.y * 2.0));
  sum += (tap(in.uv + vec2f(-h.x, h.y)) + tap(in.uv + h) + tap(in.uv + vec2f(h.x, -h.y)) + tap(in.uv - h)) * 2.0;
  return vec4f(sum.rgb / 12.0, 1.0);
}
`;

const compositeOverlayCode = /* wgsl */ `
struct Out { @builtin(position) position: vec4f, @location(0) uv: vec2f }

@vertex fn vs(@builtin(vertex_index) v: u32) -> Out {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return Out(vec4f(p, 0.0, 1.0), vec2f(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5));
}

@group(0) @binding(0) var overlay_tex: texture_2d<f32>;

@fragment fn fs(in: Out) -> @location(0) vec4f {
  return textureLoad(overlay_tex, vec2u(in.uv * vec2f(textureDimensions(overlay_tex))), 0);
}
`;

function shaderSource(code: string, module: string): ShaderSource {
  return {
    code,
    locate: (offset) => {
      const before = code.slice(0, offset);
      return {
        module,
        line: before.split("\n").length,
        column: offset - before.lastIndexOf("\n"),
      };
    },
  };
}

const uiShader = shaderSource(uiShaderCode, "icicle.ui.render");
const uiBlurShader = shaderSource(uiBlurShaderCode, "icicle.ui.backdropBlur");
const compositeOverlayShader = shaderSource(compositeOverlayCode, "icicle.ui.composite");

// Windows Terminal's gamma-incorrect target ratios at gamma 1.8, normalized as its dwrite.cpp does.
// Copyright (c) Microsoft Corporation. Licensed under the MIT license.
const norm13 = (0x10000 / (255 * 255)) * 4;
const norm24 = (0x100 / 255) * 4;
const gammaRatios = [
  (0.1469 / 4) * norm13,
  (-0.8911 / 4) * norm24,
  (1.4644 / 4) * norm13,
  (-0.3234 / 4) * norm24,
];

const premulOver: GPUBlendComponent = { srcFactor: "one", dstFactor: "one-minus-src-alpha" };

/** A view's instance list and the GPU buffers it is uploaded to, kept across frames. */
interface ViewBuffers {
  readonly list: UiInstanceList;
  readonly uniforms: GPUBuffer;
  instances: GPUBuffer;
  clips: GPUBuffer;
  stops: GPUBuffer;
  /** Bumps whenever a buffer is replaced, invalidating bind groups. */
  generation: number;
  /** What the buffers last received, to skip uploading an unchanged stream. */
  uploaded: Float32Array;
  uploadedClips: Float32Array;
  uploadedStops: Float32Array;
  group?: {
    readonly generation: number;
    readonly glyphs: GPUTexture;
    readonly group: GPUBindGroup;
  };
}

function sameFloats(a: Float32Array, b: Float32Array): boolean {
  if (a.length !== b.length) return false;
  for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
  return true;
}

/**
 * Creates the unified WebGPU instanced UI renderer and its `icicle.ui.render` Render Feature: one
 * instance stream per view in device pixels, rounded clips per instance, and a backdrop blur.
 */
export function createUiRenderer({
  session,
  views,
  atlas,
  surfaceFor,
  windowTextures,
  time,
  onAnimating,
}: UiRendererOptions): UiRenderer {
  const { device } = session;
  const images = new UiImageCache(device, windowTextures);
  /** Views drawn so far this frame: drawing one again means the next frame has begun. */
  const drawnThisFrame = new Set<string>();

  const clampSampler = (filter: GPUFilterMode, label: string) =>
    device.createSampler({
      label,
      magFilter: filter,
      minFilter: filter,
      addressModeU: "clamp-to-edge",
      addressModeV: "clamp-to-edge",
    });
  const sampler = clampSampler("linear", "icicle.ui.sampler");
  const nearestSampler = clampSampler("nearest", "icicle.ui.nearestSampler");

  const whiteTex = device.createTexture({
    label: "icicle.ui.white",
    size: [1, 1],
    format: "rgba8unorm",
    usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
  });
  device.queue.writeTexture(
    { texture: whiteTex },
    new Uint8Array([255, 255, 255, 255]),
    { bytesPerRow: 4 },
    [1, 1],
  );
  const whiteView = whiteTex.createView();

  const bindGroupLayout = device.createBindGroupLayout({
    label: "icicle.ui.layout",
    entries: [
      {
        binding: 0,
        visibility: GPUShaderStage.VERTEX | GPUShaderStage.FRAGMENT,
        buffer: { type: "uniform" },
      },
      {
        binding: 1,
        visibility: GPUShaderStage.VERTEX | GPUShaderStage.FRAGMENT,
        buffer: { type: "read-only-storage" },
      },
      {
        binding: 2,
        visibility: GPUShaderStage.VERTEX | GPUShaderStage.FRAGMENT,
        buffer: { type: "read-only-storage" },
      },
      {
        binding: 3,
        visibility: GPUShaderStage.FRAGMENT,
        texture: { sampleType: "float", viewDimension: "2d-array" },
      },
      { binding: 4, visibility: GPUShaderStage.FRAGMENT, sampler: { type: "filtering" } },
      { binding: 5, visibility: GPUShaderStage.FRAGMENT, sampler: { type: "filtering" } },
      { binding: 6, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: "float" } },
      { binding: 7, visibility: GPUShaderStage.FRAGMENT, buffer: { type: "read-only-storage" } },
    ],
  });
  const imageLayout = device.createBindGroupLayout({
    label: "icicle.ui.imageLayout",
    entries: [
      { binding: 0, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: "float" } },
    ],
  });
  const pipelineLayout = device.createPipelineLayout({
    label: "icicle.ui.pipelineLayout",
    bindGroupLayouts: [bindGroupLayout, imageLayout],
  });
  const imageGroups = new WeakMap<GPUTexture, GPUBindGroup>();
  const imageGroup = (texture: Optional<GPUTexture>): GPUBindGroup => {
    const key = texture ?? whiteTex;
    let group = imageGroups.get(key);
    if (!group) {
      group = device.createBindGroup({
        layout: imageLayout,
        entries: [{ binding: 0, resource: texture ? texture.createView() : whiteView }],
      });
      imageGroups.set(key, group);
    }
    return group;
  };

  const blurBindGroupLayout = device.createBindGroupLayout({
    label: "icicle.ui.blurLayout",
    entries: [
      { binding: 0, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: "float" } },
      { binding: 1, visibility: GPUShaderStage.FRAGMENT, sampler: { type: "filtering" } },
    ],
  });
  const blurPipelineLayout = device.createPipelineLayout({
    label: "icicle.ui.blurPipelineLayout",
    bindGroupLayouts: [blurBindGroupLayout],
  });

  function uiPipelineFor(format: GPUTextureFormat) {
    return session.pipelines.render(`icicle.ui.render/${format}`, {
      shader: () => uiShader,
      descriptor: {
        label: `icicle.ui.render/${format}`,
        layout: pipelineLayout,
        vertex: { entryPoint: "vs" },
        fragment: {
          entryPoint: "fs",
          targets: [{ format, blend: { color: premulOver, alpha: premulOver } }],
        },
      },
    });
  }

  const blurFormat: GPUTextureFormat = "rgba8unorm";
  const blurPipeline = (entryPoint: "down" | "up") =>
    session.pipelines.render(`icicle.ui.blur/${entryPoint}`, {
      shader: () => uiBlurShader,
      descriptor: {
        label: `icicle.ui.blur/${entryPoint}`,
        layout: blurPipelineLayout,
        vertex: { entryPoint: "vs" },
        fragment: { entryPoint, targets: [{ format: blurFormat }] },
      },
    });
  const blurDown = blurPipeline("down");
  const blurUp = blurPipeline("up");

  function compositePipelineFor(format: GPUTextureFormat) {
    return session.pipelines.render(`icicle.ui.composite/${format}`, {
      shader: () => compositeOverlayShader,
      descriptor: {
        label: `icicle.ui.composite/${format}`,
        layout: "auto",
        vertex: { entryPoint: "vs" },
        fragment: {
          entryPoint: "fs",
          targets: [{ format, blend: { color: premulOver, alpha: premulOver } }],
        },
      },
    });
  }

  const perView = new Map<string, ViewBuffers>();
  const storage = (label: string, size: number) =>
    device.createBuffer({ label, size, usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST });
  const buffersFor = (id: string): ViewBuffers => {
    let buffers = perView.get(id);
    if (!buffers) {
      buffers = {
        list: new UiInstanceList(),
        uniforms: device.createBuffer({
          label: "icicle.ui.uniforms",
          size: 48,
          usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
        }),
        instances: storage("icicle.ui.instances", 4096),
        clips: storage("icicle.ui.clips", 512),
        stops: storage("icicle.ui.stops", 512),
        generation: 0,
        uploaded: new Float32Array(0),
        uploadedClips: new Float32Array(0),
        uploadedStops: new Float32Array(0),
      };
      perView.set(id, buffers);
    }
    return buffers;
  };
  /** Grows `buffer` to the next power of two holding `bytes`. */
  const fit = (
    buffers: ViewBuffers,
    which: "instances" | "clips" | "stops",
    bytes: number,
  ): void => {
    const old = buffers[which];
    if (old.size >= bytes) return;
    let size = old.size;
    while (size < bytes) size *= 2;
    old.destroy();
    buffers[which] = storage(`icicle.ui.${which}`, size);
    buffers.generation++;
    if (which === "instances") buffers.uploaded = new Float32Array(0);
    else if (which === "clips") buffers.uploadedClips = new Float32Array(0);
    else buffers.uploadedStops = new Float32Array(0);
  };

  const feature: RenderFeature = {
    id: "icicle.ui.render",
    publishes: ["icicle.uiOverlay"],
    setup(graph, context: ViewContext) {
      const view = views.views.find((v) => v.id === context.id);
      if (!view) return;
      const surface = surfaceFor(view);
      if (!surface) return;

      const [vx, vy, vw, vh] = view.viewport;
      if (vw <= 0 || vh <= 0) return;
      const s = Math.max(0.5, Math.min(2.5, surface.tree.scale || 1));

      if (drawnThisFrame.has(context.id)) {
        images.endFrame();
        atlas.nextFrame();
        drawnThisFrame.clear();
      }
      drawnThisFrame.add(context.id);
      const buffers = buffersFor(context.id);
      const { list } = buffers;
      const { changed } = surface.tree.paint(list, {
        width: vw,
        height: vh,
        scale: s,
        atlas,
        controller: surface.controller,
        images,
        clear: view.clearColor,
        time: time?.(),
      });
      if (surface.tree.motion.active) onAnimating?.();
      const wantSeparate = Boolean(surface.separateOutput || surface.publishOverlay);
      const area = list.backdropArea;
      // Without a copyable target (or drawing into a separate overlay) backdrops show only their fill.
      const capture =
        area && !wantSeparate && (view.target.usage & GPUTextureUsage.COPY_SRC) !== 0
          ? backdropCapture(area, vw, vh)
          : undefined;
      const snapshot = capture && capture.rect[2] > 0 && capture.rect[3] > 0 ? capture : undefined;

      fit(buffers, "instances", list.instances.byteLength);
      fit(buffers, "clips", list.clips.byteLength);
      fit(buffers, "stops", list.stops.byteLength);
      const instances = list.instances;
      const clips = list.clips;
      const stops = list.stops;
      // An unchanged paint left the list as uploaded, unless a buffer was just regrown.
      const stale = (data: Float32Array, uploaded: Float32Array): boolean =>
        (changed || uploaded.length !== data.length) && !sameFloats(data, uploaded);
      const uploadInstances = stale(instances, buffers.uploaded);
      const uploadClips = stale(clips, buffers.uploadedClips);
      const uploadStops = stale(stops, buffers.uploadedStops);
      if (uploadInstances) buffers.uploaded = instances.slice();
      if (uploadClips) buffers.uploadedClips = clips.slice();
      if (uploadStops) buffers.uploadedStops = stops.slice();
      const uniformBuf = graph.importBuffer("uiUniform", buffers.uniforms);
      const instanceBuf = graph.importBuffer("uiInstances", buffers.instances);
      const clipBuf = graph.importBuffer("uiClips", buffers.clips);
      const stopBuf = graph.importBuffer("uiStops", buffers.stops);
      const uniformData = new Float32Array([
        vw,
        vh,
        s,
        0,
        ...gammaRatios,
        ...(snapshot?.rect ?? [0, 0, 0, 0]),
      ]);
      graph.copyPass(
        "uiUpload",
        {
          writes: [
            [uniformBuf, "copy-dst"],
            [instanceBuf, "copy-dst"],
            [clipBuf, "copy-dst"],
            [stopBuf, "copy-dst"],
          ],
        },
        (_, r) => {
          device.queue.writeBuffer(r.buffer(uniformBuf), 0, uniformData);
          if (uploadInstances && instances.byteLength > 0) {
            device.queue.writeBuffer(r.buffer(instanceBuf), 0, instances);
          }
          if (uploadClips) device.queue.writeBuffer(r.buffer(clipBuf), 0, clips);
          if (uploadStops && stops.byteLength > 0) {
            device.queue.writeBuffer(r.buffer(stopBuf), 0, stops);
          }
        },
      );

      const targetFormat = view.target.format;
      const glyphs = atlas.sync(device);
      const allBatches = list.batches.map((b) => ({ ...b }));

      const encodeDraws = (
        pass: GPURenderPassEncoder,
        resources: PassResources,
        cached: ReturnType<typeof uiPipelineFor>,
        originX: number,
        originY: number,
        backdropHandle?: Optional<GraphTexture>,
        batches = allBatches,
      ): void => {
        const { pipeline } = cached;
        if (!pipeline || batches.length === 0) return;
        pass.setViewport(originX, originY, vw, vh, 0, 1);
        pass.setPipeline(pipeline);
        const backdrop = backdropHandle ? resources.texture(backdropHandle) : undefined;
        // A transient backdrop texture changes from frame to frame, so its group does too.
        if (
          backdrop ||
          buffers.group?.generation !== buffers.generation ||
          buffers.group.glyphs !== glyphs
        ) {
          buffers.group = {
            generation: backdrop ? -1 : buffers.generation,
            glyphs,
            group: device.createBindGroup({
              layout: bindGroupLayout,
              entries: [
                { binding: 0, resource: { buffer: resources.buffer(uniformBuf) } },
                { binding: 1, resource: { buffer: resources.buffer(instanceBuf) } },
                { binding: 2, resource: { buffer: resources.buffer(clipBuf) } },
                { binding: 3, resource: glyphs.createView({ dimension: "2d-array" }) },
                { binding: 4, resource: sampler },
                { binding: 5, resource: nearestSampler },
                { binding: 6, resource: backdrop ? backdrop.createView() : whiteView },
                { binding: 7, resource: { buffer: resources.buffer(stopBuf) } },
              ],
            }),
          };
        }
        pass.setBindGroup(0, buffers.group.group);
        for (const batch of batches) {
          pass.setBindGroup(1, imageGroup(batch.texture ?? undefined));
          pass.draw(6, batch.count, 0, batch.first);
        }
      };

      const uiReads = [
        [uniformBuf, "uniform"],
        [instanceBuf, "storage"],
        [clipBuf, "storage"],
        [stopBuf, "storage"],
      ] as const;

      if (wantSeparate) {
        const overlayFormat = surface.separateOutput?.format ?? targetFormat;
        const overlayPipe = uiPipelineFor(overlayFormat);
        const overlay = graph.createTexture("uiOverlay", {
          format: overlayFormat,
          size: [vw, vh],
          clear: [0, 0, 0, 0],
        });
        graph.rasterPass("uiOverlay", { color: [overlay], reads: uiReads }, (pass, resources) =>
          encodeDraws(pass, resources, overlayPipe, 0, 0),
        );
        if (surface.publishOverlay) {
          graph.publish("icicle.uiOverlay", overlay);
        }
        if (surface.separateOutput) {
          const dst = graph.importTexture("uiSeparateOutput", surface.separateOutput);
          graph.copyPass(
            "uiSeparateCopy",
            {
              reads: [[overlay, "copy-src"]],
              writes: [[dst, "copy-dst"]],
            },
            (encoder, resources) => {
              const srcTex = resources.texture(overlay);
              const dstTex = resources.texture(dst);
              encoder.copyTextureToTexture({ texture: srcTex }, { texture: dstTex }, [
                Math.min(srcTex.width, dstTex.width),
                Math.min(srcTex.height, dstTex.height),
              ]);
            },
          );
          graph.output(dst);
        }
        const compCached = compositePipelineFor(targetFormat);
        graph.rasterPass(
          "uiComposite",
          { color: [context.target], reads: [[overlay, "sampled"]] },
          (pass, resources) => {
            const { pipeline } = compCached;
            if (!pipeline) return;
            pass.setViewport(vx, vy, vw, vh, 0, 1);
            pass.setPipeline(pipeline);
            pass.setBindGroup(
              0,
              device.createBindGroup({
                layout: pipeline.getBindGroupLayout(0),
                entries: [{ binding: 0, resource: resources.texture(overlay).createView() }],
              }),
            );
            pass.draw(3);
          },
        );
        return;
      }

      const targetPipe = uiPipelineFor(targetFormat);
      if (!snapshot || !area) {
        graph.rasterPass("uiDraw", { color: [context.target], reads: uiReads }, (pass, resources) =>
          encodeDraws(pass, resources, targetPipe, vx, vy),
        );
        return;
      }

      // Draw up to the first backdrop, snapshot and blur what is there, then draw the rest.
      const below = allBatches.filter((b) => b.first < area.first);
      const above = allBatches.filter((b) => b.first >= area.first);
      graph.rasterPass("uiDraw", { color: [context.target], reads: uiReads }, (pass, resources) =>
        encodeDraws(pass, resources, targetPipe, vx, vy, undefined, below),
      );
      const [cx, cy, cw, ch] = snapshot.rect;
      const sizes = Array.from({ length: snapshot.levels + 1 }, (_, k) => [
        Math.max(1, Math.ceil(cw / 2 ** k)),
        Math.max(1, Math.ceil(ch / 2 ** k)),
      ]);
      const copied = graph.createTexture("uiBackdropSrc", { format: targetFormat, size: [cw, ch] });
      graph.copyPass(
        "uiBackdropCopy",
        { reads: [[context.target, "copy-src"]], writes: [[copied, "copy-dst"]] },
        (encoder, r) =>
          encoder.copyTextureToTexture(
            { texture: r.texture(context.target), origin: [vx + cx, vy + cy] },
            { texture: r.texture(copied) },
            [cw, ch],
          ),
      );
      const blurPass = (
        name: string,
        cached: typeof blurDown,
        src: GraphTexture,
        size: readonly number[],
      ): GraphTexture => {
        const out = graph.createTexture(name, {
          format: blurFormat,
          size: [size[0] as number, size[1] as number],
        });
        graph.rasterPass(name, { color: [out], reads: [[src, "sampled"]] }, (pass, r) => {
          if (!cached.pipeline) return;
          pass.setPipeline(cached.pipeline);
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: blurBindGroupLayout,
              entries: [
                { binding: 0, resource: r.texture(src).createView() },
                { binding: 1, resource: sampler },
              ],
            }),
          );
          pass.draw(3);
        });
        return out;
      };
      let blurred = copied;
      for (let k = 1; k <= snapshot.levels; k++) {
        blurred = blurPass(`uiBlurDown${k}`, blurDown, blurred, sizes[k] as number[]);
      }
      for (let k = snapshot.levels - 1; k >= 0; k--) {
        blurred = blurPass(`uiBlurUp${k}`, blurUp, blurred, sizes[k] as number[]);
      }
      const backdrop = blurred;
      graph.rasterPass(
        "uiDrawOverBackdrop",
        { color: [context.target], reads: [...uiReads, [backdrop, "sampled"]] },
        (pass, resources) => encodeDraws(pass, resources, targetPipe, vx, vy, backdrop, above),
      );
    },
  };

  return {
    atlas,
    feature,
    destroy() {
      for (const { uniforms, instances, clips, stops } of perView.values()) {
        uniforms.destroy();
        instances.destroy();
        clips.destroy();
        stops.destroy();
      }
      perView.clear();
      whiteTex.destroy();
      images.destroy();
      atlas.destroy();
    },
  };
}
