import type { Nullable, Optional, WindowTextures } from "@icicle-engine/core";
import type {
  GpuSession,
  GraphTexture,
  RenderFeature,
  RenderPath,
  ShaderSource,
  ViewContext,
} from "@icicle-engine/gpu";
import type { CameraView } from "@icicle-engine/render";
import { GlyphAtlas } from "./glyph-atlas.ts";
import type { UiInteractionController } from "./interaction.ts";
import type { LayoutRect } from "./layout.ts";
import type { LaidOutUiNode, UiColor, UiTree } from "./ui-tree.ts";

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
  readonly atlas?: Optional<GlyphAtlas>;
  /** Resolves the `UiSurface` to draw for `view`; returning undefined draws nothing for that view. */
  readonly surfaceFor: (view: CameraView) => Optional<UiSurface>;
  /** Where image nodes' `windowTexture` is looked up; without it they show only their background. */
  readonly windowTextures?: Optional<WindowTextures>;
}

export interface UiRenderer {
  readonly atlas: GlyphAtlas;
  readonly feature: RenderFeature;
  destroy(): void;
}

const INSTANCE_FLOATS = 28;
const INSTANCE_BYTES = INSTANCE_FLOATS * 4;

const uiShaderCode = /* wgsl */ `
override decode_srgb: bool;

struct UiUniforms {
  viewport: vec4f, // x, y, logicalW, logicalH
  flags: vec4f,    // x: hasBackdrop (0 or 1), y: uiScale, zw: unused
}

struct UiInstance {
  rect: vec4f,         // kind 0..3,5,6: x, y, w, h; kind 4 (line): x0, y0, x1, y1; kind 7 (triangle): x0, y0, x1, y1
  uv_rect: vec4f,      // u0, v0, u1, v1 (kind 7 triangle: x2, y2, 0, 0)
  color: vec4f,        // sRGB RGBA (or sphere albedo for kind 6)
  border_color: vec4f, // sRGB RGBA (or sphere metallic, roughness, shadingModel, 0 for kind 6)
  params: vec4f,       // x: radius or strokeWidth, y: borderWidth, z: kind (0=rect,1=glyph,2=tex,3=9slice,4=line,5=shadow,6=sphere,7=triangle,8=premultiplied tex), w: topHighlight
  nine_slice: vec4f,   // left, top, right, bottom (px)
  tex_size: vec4f,     // texW, texH, shadowBlur or backdropBlur, shadowOffsetY
}

@group(0) @binding(0) var<uniform> u_view: UiUniforms;
@group(0) @binding(1) var<storage, read> instances: array<UiInstance>;
@group(0) @binding(2) var glyph_tex: texture_2d<f32>;
@group(0) @binding(3) var icon_tex: texture_2d<f32>;
@group(0) @binding(4) var ui_sampler: sampler;
@group(0) @binding(5) var backdrop_tex: texture_2d<f32>;

struct Varyings {
  @builtin(position) position: vec4f,
  @location(0) local_pos: vec2f,
  @location(1) uv: vec2f,
  @location(2) screen_uv: vec2f,
  @location(3) @interpolate(flat) idx: u32,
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
  let kind = u32(inst.params.z + 0.5);
  let c = corners[v];
  var px = vec2f(0.0);
  var local_pos = vec2f(0.0);

  if (kind == 4u) {
    let pad = inst.params.x * 0.5 + 2.0;
    let bmin = min(inst.rect.xy, inst.rect.zw) - vec2f(pad);
    let bmax = max(inst.rect.xy, inst.rect.zw) + vec2f(pad);
    px = mix(bmin, bmax, c);
    local_pos = px;
  } else if (kind == 7u) {
    let a = inst.rect.xy;
    let b = inst.rect.zw;
    let pt2 = inst.uv_rect.xy;
    let bmin = min(a, min(b, pt2)) - vec2f(2.0);
    let bmax = max(a, max(b, pt2)) + vec2f(2.0);
    px = mix(bmin, bmax, c);
    local_pos = px;
  } else if (kind == 5u) {
    let blur = max(inst.tex_size.z, 1.0);
    let bmin = inst.rect.xy - vec2f(blur) + vec2f(0.0, inst.tex_size.w);
    let bmax = inst.rect.xy + inst.rect.zw + vec2f(blur) + vec2f(0.0, inst.tex_size.w);
    px = mix(bmin, bmax, c);
    local_pos = px - (inst.rect.xy + vec2f(0.0, inst.tex_size.w));
  } else {
    px = inst.rect.xy + c * inst.rect.zw;
    local_pos = c * inst.rect.zw;
  }

  let screen_uv = vec2f(
    px.x / max(u_view.viewport.z, 1.0),
    px.y / max(u_view.viewport.w, 1.0),
  );
  let ndc = vec2f(screen_uv.x * 2.0 - 1.0, 1.0 - screen_uv.y * 2.0);
  let uv = mix(inst.uv_rect.xy, inst.uv_rect.zw, c);
  return Varyings(vec4f(ndc, 0.0, 1.0), local_pos, uv, screen_uv, i);
}

fn srgb_to_linear(c: vec3f) -> vec3f {
  return select(pow((c + 0.055) / 1.055, vec3f(2.4)), c / 12.92, c <= vec3f(0.04045));
}

fn linear_to_srgb(c: vec3f) -> vec3f {
  let clamped = max(c, vec3f(0.0));
  return select(1.055 * pow(clamped, vec3f(1.0 / 2.4)) - 0.055, clamped * 12.92, clamped <= vec3f(0.0031308));
}

fn sd_rounded_box(p: vec2f, half_size: vec2f, radius: f32) -> f32 {
  let r = min(radius, min(half_size.x, half_size.y));
  let q = abs(p) - half_size + vec2f(r);
  return length(max(q, vec2f(0.0))) + min(max(q.x, q.y), 0.0) - r;
}

fn sd_segment(p: vec2f, a: vec2f, b: vec2f) -> f32 {
  let pa = p - a;
  let ba = b - a;
  let denom = max(dot(ba, ba), 1e-6);
  let h = clamp(dot(pa, ba) / denom, 0.0, 1.0);
  return length(pa - ba * h);
}

fn sd_triangle(p: vec2f, p0: vec2f, p1: vec2f, p2: vec2f) -> f32 {
  let e0 = p1 - p0;
  let e1 = p2 - p1;
  let e2 = p0 - p2;
  let area2 = e0.x * e2.y - e0.y * e2.x;
  if (abs(area2) < 1e-5) {
    return 1e6;
  }
  let v0 = p - p0;
  let v1 = p - p1;
  let v2 = p - p2;
  let pq0 = v0 - e0 * clamp(dot(v0, e0) / max(dot(e0, e0), 1e-6), 0.0, 1.0);
  let pq1 = v1 - e1 * clamp(dot(v1, e1) / max(dot(e1, e1), 1e-6), 0.0, 1.0);
  let pq2 = v2 - e2 * clamp(dot(v2, e2) / max(dot(e2, e2), 1e-6), 0.0, 1.0);
  let s = sign(area2);
  let d = min(
    min(
      vec2f(dot(pq0, pq0), s * (v0.x * e0.y - v0.y * e0.x)),
      vec2f(dot(pq1, pq1), s * (v1.x * e1.y - v1.y * e1.x)),
    ),
    vec2f(dot(pq2, pq2), s * (v2.x * e2.y - v2.y * e2.x)),
  );
  return -sqrt(max(d.x, 0.0)) * sign(d.y);
}

fn map_nine_slice(coord: f32, size: f32, slice_a: f32, slice_b: f32, tex_len: f32) -> f32 {
  let inv_tex = 1.0 / max(tex_len, 1.0);
  if (coord < slice_a) {
    return coord * inv_tex;
  }
  if (coord > size - slice_b) {
    return (tex_len - (size - coord)) * inv_tex;
  }
  let mid_dst = max(size - slice_a - slice_b, 0.0001);
  let mid_src = max(tex_len - slice_a - slice_b, 0.0);
  let t = (coord - slice_a) / mid_dst;
  return (slice_a + t * mid_src) * inv_tex;
}

@fragment fn fs(in: Varyings) -> @location(0) vec4f {
  let inst = instances[in.idx];
  let kind = u32(inst.params.z + 0.5);
  let half_size = inst.rect.zw * 0.5;
  let box_d = sd_rounded_box(in.local_pos - half_size, half_size, inst.params.x);
  let aa = max(fwidth(box_d), 0.5 / max(u_view.flags.y, 1.0));
  var out_color = vec4f(0.0);

  if (kind == 1u) {
    let cov = textureSampleLevel(glyph_tex, ui_sampler, in.uv, 0.0).r;
    if (cov <= 0.002) {
      discard;
    }
    out_color = vec4f(inst.color.rgb, inst.color.a * cov);
  } else if (kind == 4u) {
    let d = sd_segment(in.local_pos, inst.rect.xy, inst.rect.zw) - inst.params.x * 0.5;
    let px_aa = 0.65 / max(u_view.flags.y, 0.5);
    let cov = 1.0 - smoothstep(-px_aa, px_aa, d);
    if (cov <= 0.002) {
      discard;
    }
    out_color = vec4f(inst.color.rgb, inst.color.a * cov);
  } else if (kind == 7u) {
    let d = sd_triangle(in.local_pos, inst.rect.xy, inst.rect.zw, inst.uv_rect.xy);
    let px_aa = 0.6 / max(u_view.flags.y, 0.5);
    let cov = 1.0 - smoothstep(-px_aa, px_aa, d);
    if (cov <= 0.002) {
      discard;
    }
    out_color = vec4f(inst.color.rgb, inst.color.a * cov);
  } else if (kind == 5u) {
    let blur = max(inst.tex_size.z, 1.0);
    let t = clamp(1.0 - (box_d + blur * 0.15) / blur, 0.0, 1.0);
    let cov = t * t * (3.0 - 2.0 * t);
    if (cov <= 0.002) {
      discard;
    }
    out_color = vec4f(inst.color.rgb, inst.color.a * cov);
  } else if (kind == 6u) {
    // Analytical 3D lit material preview sphere (PBR / Unlit / Toon).
    let r = min(half_size.x, half_size.y);
    let p = (in.local_pos - half_size) / max(r, 1.0);
    let dist = length(p);
    let edge = 1.0 - smoothstep(1.0 - 1.5 / max(r, 1.0), 1.0 + 0.5 / max(r, 1.0), dist);
    if (edge <= 0.002) {
      discard;
    }
    let nz = sqrt(max(0.0, 1.0 - dot(p, p)));
    let n = normalize(vec3f(p.x, -p.y, nz));
    let v = vec3f(0.0, 0.0, 1.0);
    let l = normalize(vec3f(-0.48, 0.62, 0.62));
    let h = normalize(l + v);
    let albedo = inst.color.rgb;
    let metallic = clamp(inst.border_color.r, 0.0, 1.0);
    let rough = clamp(inst.border_color.g, 0.05, 1.0);
    let model = u32(inst.border_color.b + 0.5);

    var lit = albedo;
    if (model == 0u) {
      let ndotl = max(dot(n, l), 0.0);
      let ndoth = max(dot(n, h), 0.0);
      let fresnel = pow(1.0 - max(dot(n, v), 0.0), 4.0);
      let shininess = mix(96.0, 6.0, rough * rough);
      let spec_strength = mix(0.28, 1.15, metallic) * (1.0 - rough * 0.6);
      let spec_col = mix(vec3f(1.0), albedo, metallic);
      let env_sky = mix(vec3f(0.11, 0.13, 0.18), vec3f(0.45, 0.56, 0.72), n.y * 0.5 + 0.5);
      let diffuse = albedo * (1.0 - metallic * 0.75) * (0.24 + 0.85 * ndotl);
      let spec = spec_col * pow(ndoth, shininess) * spec_strength;
      let rim = mix(vec3f(0.65, 0.8, 1.0), albedo, metallic) * fresnel * (0.35 + 0.45 * (1.0 - rough));
      lit = clamp(diffuse + env_sky * metallic * (0.45 - 0.25 * rough) + spec + rim, vec3f(0.0), vec3f(1.0));
    } else if (model == 2u) {
      let ndotl = max(dot(n, l), 0.0);
      let band = select(select(0.32, 0.68, ndotl > 0.25), 1.0, ndotl > 0.66);
      let rim = smoothstep(0.55, 0.8, 1.0 - max(dot(n, v), 0.0)) * 0.28;
      lit = clamp(albedo * band + vec3f(rim), vec3f(0.0), vec3f(1.0));
    }
    out_color = vec4f(lit, inst.color.a * edge);
  } else {
    let fill_cov = 1.0 - smoothstep(-aa, aa, box_d);
    if (fill_cov <= 0.001) {
      discard;
    }

    if (kind == 2u || kind == 8u) {
      let tex = textureSampleLevel(icon_tex, ui_sampler, in.uv, 0.0);
      // The output premultiplies again, so a premultiplied texture is made straight first.
      let rgb = select(tex.rgb, tex.rgb / max(tex.a, 1e-6), kind == 8u);
      out_color = vec4f(rgb * inst.color.rgb, tex.a * inst.color.a * fill_cov);
    } else if (kind == 3u) {
      let su = map_nine_slice(in.local_pos.x, inst.rect.z, inst.nine_slice.x, inst.nine_slice.z, inst.tex_size.x);
      let sv = map_nine_slice(in.local_pos.y, inst.rect.w, inst.nine_slice.y, inst.nine_slice.w, inst.tex_size.y);
      let uv9 = mix(inst.uv_rect.xy, inst.uv_rect.zw, vec2f(su, sv));
      let tex = textureSampleLevel(icon_tex, ui_sampler, uv9, 0.0);
      out_color = vec4f(tex.rgb * inst.color.rgb, tex.a * inst.color.a * fill_cov);
    } else {
      var fill_rgb = inst.color.rgb;
      let sheen = inst.params.w;
      if (sheen > 0.001) {
        let top_band = 1.0 - smoothstep(0.0, 2.0, in.local_pos.y);
        let grad = (1.0 - clamp(in.local_pos.y / max(inst.rect.w, 1.0), 0.0, 1.0)) * 0.35;
        fill_rgb = clamp(fill_rgb + vec3f(sheen * (top_band * 0.72 + grad * 0.25)), vec3f(0.0), vec3f(1.0));
      }

      let use_blur = inst.tex_size.z > 0.001 && u_view.flags.x > 0.5;
      var effective_fill = fill_rgb;
      var effective_alpha = inst.color.a;
      if (use_blur) {
        // Real-time frosted-glass backdrop composite: sample blurred 3D framebuffer & tint cleanly.
        let bg_sample = textureSampleLevel(backdrop_tex, ui_sampler, clamp(in.screen_uv, vec2f(0.0), vec2f(1.0)), 0.0).rgb;
        let bg_srgb = select(bg_sample, linear_to_srgb(bg_sample), decode_srgb);
        let glass_mix = clamp(inst.color.a, 0.15, 0.96);
        effective_fill = mix(bg_srgb, fill_rgb, glass_mix);
        effective_alpha = 1.0;
      }

      let bw = inst.params.y;
      if (bw > 0.0 && inst.border_color.a > 0.0) {
        let inner_cov = 1.0 - smoothstep(-aa, aa, box_d + bw);
        let ring_t = select(0.0, clamp(1.0 - inner_cov / fill_cov, 0.0, 1.0), fill_cov > 0.0001);
        let ba = inst.border_color.a * ring_t;
        let comp_a = ba + effective_alpha * (1.0 - ba);
        let rgb = select(
          vec3f(0.0),
          (inst.border_color.rgb * ba + effective_fill * effective_alpha * (1.0 - ba)) / comp_a,
          comp_a > 0.0001,
        );
        out_color = vec4f(rgb, comp_a * fill_cov);
      } else {
        out_color = vec4f(effective_fill, effective_alpha * fill_cov);
      }
    }
  }

  let rgb = select(out_color.rgb, srgb_to_linear(out_color.rgb), decode_srgb);
  return vec4f(rgb * out_color.a, out_color.a);
}
`;

const uiBlurShaderCode = /* wgsl */ `
struct BlurUniforms {
  direction: vec2f, // (1/w, 0) or (0, 1/h)
  _pad: vec2f,
}

@group(0) @binding(0) var<uniform> u_blur: BlurUniforms;
@group(0) @binding(1) var src_tex: texture_2d<f32>;
@group(0) @binding(2) var blur_sampler: sampler;

struct Out {
  @builtin(position) position: vec4f,
  @location(0) uv: vec2f,
}

@vertex fn vs(@builtin(vertex_index) v: u32) -> Out {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return Out(vec4f(p, 0.0, 1.0), vec2f(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5));
}

@fragment fn fs(in: Out) -> @location(0) vec4f {
  // 9-tap separable Gaussian blur tuned for smooth visionOS/macOS-style frosted glass.
  let step = u_blur.direction;
  var acc = textureSampleLevel(src_tex, blur_sampler, in.uv, 0.0).rgb * 0.227027;
  acc += textureSampleLevel(src_tex, blur_sampler, clamp(in.uv + step * 1.384615, vec2f(0.0), vec2f(1.0)), 0.0).rgb * 0.316216;
  acc += textureSampleLevel(src_tex, blur_sampler, clamp(in.uv - step * 1.384615, vec2f(0.0), vec2f(1.0)), 0.0).rgb * 0.316216;
  acc += textureSampleLevel(src_tex, blur_sampler, clamp(in.uv + step * 3.230769, vec2f(0.0), vec2f(1.0)), 0.0).rgb * 0.070270;
  acc += textureSampleLevel(src_tex, blur_sampler, clamp(in.uv - step * 3.230769, vec2f(0.0), vec2f(1.0)), 0.0).rgb * 0.070270;
  return vec4f(acc, 1.0);
}
`;

const uiShader: ShaderSource = {
  code: uiShaderCode,
  locate: (offset) => {
    const before = uiShaderCode.slice(0, offset);
    return {
      module: "icicle.ui.render",
      line: before.split("\n").length,
      column: offset - before.lastIndexOf("\n"),
    };
  },
};

const uiBlurShader: ShaderSource = {
  code: uiBlurShaderCode,
  locate: (offset) => {
    const before = uiBlurShaderCode.slice(0, offset);
    return {
      module: "icicle.ui.backdropBlur",
      line: before.split("\n").length,
      column: offset - before.lastIndexOf("\n"),
    };
  },
};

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

const compositeOverlayShader: ShaderSource = {
  code: compositeOverlayCode,
  locate: (offset) => {
    const before = compositeOverlayCode.slice(0, offset);
    return {
      module: "icicle.ui.composite",
      line: before.split("\n").length,
      column: offset - before.lastIndexOf("\n"),
    };
  },
};

const premulOver: GPUBlendComponent = { srcFactor: "one", dstFactor: "one-minus-src-alpha" };

interface DrawBatch {
  readonly first: number;
  count: number;
  readonly scissor: Nullable<LayoutRect>;
  readonly texture: Nullable<GPUTexture>;
}

function sameScissor(a: Nullable<LayoutRect>, b: Nullable<LayoutRect>): boolean {
  if (a === b) return true;
  if (a === null || b === null) return false;
  return a.x === b.x && a.y === b.y && a.width === b.width && a.height === b.height;
}

function applyOpacity(color: UiColor, opacity: number): UiColor {
  return [color[0], color[1], color[2], color[3] * opacity];
}

/** Collects flattened instanced primitives and scissor/texture batches for one laid-out UI tree. */
function buildUiInstances(
  surface: UiSurface,
  atlas: GlyphAtlas,
  viewportW: number,
  viewportH: number,
  clearColor: Optional<readonly [number, number, number, number]>,
  uiScale = 1,
  windowTextures?: Optional<WindowTextures>,
): {
  readonly data: Float32Array;
  readonly batches: readonly DrawBatch[];
  readonly count: number;
  readonly usesBackdropBlur: boolean;
} {
  const s = Math.max(0.5, Math.min(2.5, uiScale));
  const snapPx = (v: number): number => Math.round(v * s) / s;
  surface.tree.setViewport(viewportW, viewportH);
  const paintList = surface.tree.layout((text, fontSize, family, weight) =>
    atlas.measureText(text, fontSize, family, weight, s),
  );
  const ctrl = surface.controller;
  const inputState = ctrl?.state;

  const floats: number[] = [];
  const batches: DrawBatch[] = [];
  let count = 0;
  let usesBackdropBlur = false;

  const pushInstance = (
    scissor: Nullable<LayoutRect>,
    texture: Nullable<GPUTexture>,
    rect: readonly [number, number, number, number],
    uv: readonly [number, number, number, number],
    color: UiColor,
    borderColor: UiColor,
    radius: number,
    borderWidth: number,
    kind: 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8,
    nineSlice: readonly [number, number, number, number] = [0, 0, 0, 0],
    texSize: readonly [number, number, number, number] = [1, 1, 0, 0],
    topHighlight = 0,
  ): void => {
    if (kind !== 4 && kind !== 7 && (rect[2] <= 0 || rect[3] <= 0)) return;
    const prev = batches[batches.length - 1];
    if (prev && prev.texture === texture && sameScissor(prev.scissor, scissor)) {
      prev.count++;
    } else {
      batches.push({ first: count, count: 1, scissor, texture });
    }
    floats.push(
      rect[0],
      rect[1],
      rect[2],
      rect[3],
      uv[0],
      uv[1],
      uv[2],
      uv[3],
      color[0],
      color[1],
      color[2],
      color[3],
      borderColor[0],
      borderColor[1],
      borderColor[2],
      borderColor[3],
      radius,
      borderWidth,
      kind,
      topHighlight,
      nineSlice[0],
      nineSlice[1],
      nineSlice[2],
      nineSlice[3],
      texSize[0],
      texSize[1],
      texSize[2],
      texSize[3],
    );
    count++;
  };

  if (clearColor !== undefined && clearColor[3] > 0) {
    pushInstance(
      null,
      null,
      [0, 0, viewportW, viewportH],
      [0, 0, 1, 1],
      clearColor,
      [0, 0, 0, 0],
      0,
      0,
      0,
    );
  }

  for (const item of paintList) {
    emitNode(item);
  }

  function emitNode(item: LaidOutUiNode): void {
    const { node, x, y, width, height, contentX, contentY, clipRect, effectiveOpacity } = item;
    if (effectiveOpacity <= 0) return;
    const style = node.style ?? {};
    const shown = node.kind === "image" ? node.windowTexture : undefined;
    const windowTexture = shown && windowTextures?.get(shown.app, shown.window);
    const isHovered = inputState?.hoveredId === node.id;
    const isActive = inputState?.activeId === node.id;
    const isFocused = inputState?.focusedId === node.id;

    let bg = style.backgroundColor;
    if (isActive && style.activeBackgroundColor) bg = style.activeBackgroundColor;
    else if (isHovered && style.hoverBackgroundColor) bg = style.hoverBackgroundColor;

    const borderColor =
      isFocused && style.focusBorderColor
        ? style.focusBorderColor
        : (style.borderColor ?? ([0, 0, 0, 0] as const));
    const borderWidth = style.borderWidth ?? 0;
    const radius = style.borderRadius ?? 0;
    const shadowBlur = style.shadowBlur ?? 0;
    const backdropBlur = style.backdropBlur ?? 0;
    if (backdropBlur > 0) usesBackdropBlur = true;

    if (shadowBlur > 0) {
      const shadowColor = applyOpacity(
        style.shadowColor ?? ([0, 0, 0, 0.42] as const),
        effectiveOpacity,
      );
      pushInstance(
        clipRect,
        null,
        [x, y, width, height],
        [0, 0, 1, 1],
        shadowColor,
        [0, 0, 0, 0],
        radius,
        0,
        5,
        [0, 0, 0, 0],
        [1, 1, shadowBlur, style.shadowOffsetY ?? Math.round(shadowBlur * 0.25)],
      );
    }

    if (style.materialSphere) {
      const ms = style.materialSphere;
      pushInstance(
        clipRect,
        null,
        [x, y, width, height],
        [0, 0, 1, 1],
        applyOpacity(bg ?? [0.5, 0.7, 0.95, 1], effectiveOpacity),
        [ms.metallic, ms.roughness, ms.shadingModel, 1],
        0,
        0,
        6,
      );
    } else if (windowTexture) {
      pushInstance(
        clipRect,
        windowTexture,
        [x, y, width, height],
        style.uvRect ?? [0, 0, 1, 1],
        applyOpacity(style.color ?? [1, 1, 1, 1], effectiveOpacity),
        [0, 0, 0, 0],
        radius,
        0,
        8,
      );
    } else if (node.kind === "image" && node.texture) {
      const tint = applyOpacity(style.color ?? [1, 1, 1, 1], effectiveOpacity);
      const uv = style.uvRect ?? ([0, 0, 1, 1] as const);
      if (style.nineSlice) {
        const ns = style.nineSlice;
        pushInstance(
          clipRect,
          node.texture,
          [x, y, width, height],
          uv,
          tint,
          [0, 0, 0, 0],
          radius,
          0,
          3,
          [ns.left, ns.top, ns.right, ns.bottom],
          [ns.texWidth ?? node.texture.width, ns.texHeight ?? node.texture.height, 0, 0],
        );
      } else {
        pushInstance(
          clipRect,
          node.texture,
          [x, y, width, height],
          uv,
          tint,
          [0, 0, 0, 0],
          radius,
          0,
          2,
        );
      }
    } else if (bg || borderWidth > 0 || backdropBlur > 0) {
      pushInstance(
        clipRect,
        null,
        [x, y, width, height],
        [0, 0, 1, 1],
        applyOpacity(bg ?? [0, 0, 0, 0], effectiveOpacity),
        applyOpacity(borderColor, effectiveOpacity),
        radius,
        borderWidth,
        0,
        [0, 0, 0, 0],
        [1, 1, backdropBlur, 0],
        style.topHighlight ?? 0,
      );
    }

    // Crisp GPU analytical SDF vector strokes (icons, gizmo shafts, node-graph wires).
    if (node.vectorPaths && node.vectorPaths.length > 0) {
      const defaultStrokeColor = applyOpacity(style.color ?? [1, 1, 1, 1], effectiveOpacity);
      for (const stroke of node.vectorPaths) {
        const pts = stroke.points;
        if (pts.length < 2) continue;
        const strokeW = stroke.width ?? 1.5;
        const strokeColor = stroke.color
          ? applyOpacity(stroke.color, effectiveOpacity)
          : defaultStrokeColor;
        const segCount = stroke.closed ? pts.length : pts.length - 1;
        for (let s = 0; s < segCount; s++) {
          const a = pts[s] as readonly [number, number];
          const b = pts[(s + 1) % pts.length] as readonly [number, number];
          pushInstance(
            clipRect,
            null,
            [x + a[0], y + a[1], x + b[0], y + b[1]],
            [0, 0, 1, 1],
            strokeColor,
            [0, 0, 0, 0],
            strokeW,
            0,
            4,
          );
        }
      }
    }

    // Crisp GPU analytical SDF filled triangles (3D gizmo arrowheads, cubes, planar drag handles).
    if (node.vectorTriangles && node.vectorTriangles.length > 0) {
      for (const tri of node.vectorTriangles) {
        const [a, b, c] = tri.points;
        pushInstance(
          clipRect,
          null,
          [x + a[0], y + a[1], x + b[0], y + b[1]],
          [x + c[0], y + c[1], 0, 0],
          applyOpacity(tri.color, effectiveOpacity),
          [0, 0, 0, 0],
          0,
          0,
          7,
        );
      }
    }

    // Render baseline-aligned, integer-pixel-snapped text for text, button, or input nodes.
    const rawText = ctrl ? ctrl.displayTextFor(node) : (node.text ?? "");
    const displayText = rawText.length > 0 ? rawText : (node.placeholder ?? "");
    const usingPlaceholder = rawText.length === 0 && (node.placeholder?.length ?? 0) > 0;
    if (
      (node.kind === "text" || node.kind === "button" || node.kind === "input") &&
      displayText.length > 0
    ) {
      const fontSize = Math.max(6, style.fontSize ?? 14);
      const physFontSize = Math.max(6, Math.round(fontSize * s));
      const family = style.fontFamily ?? "sans";
      const weight = style.fontWeight ?? "normal";
      const lineHeight = style.lineHeight ?? Math.ceil(fontSize * 1.35);
      const baseColor = style.color ?? ([1, 1, 1, 1] as const);
      const textColor = applyOpacity(
        usingPlaceholder
          ? [baseColor[0], baseColor[1], baseColor[2], baseColor[3] * 0.48]
          : baseColor,
        effectiveOpacity,
      );
      const refGlyph = atlas.getGlyph(0x48, physFontSize, family, weight);
      const ascent = refGlyph.ascent / s;
      const capHeight = refGlyph.bearingY > 0 ? refGlyph.bearingY / s : Math.round(fontSize * 0.72);
      const lines = displayText.split("\n");
      const align = style.textAlign ?? "left";

      for (let lineIdx = 0; lineIdx < lines.length; lineIdx++) {
        const line = lines[lineIdx] as string;
        const [lineW] =
          align === "left" ? [0] : atlas.measureText(line, fontSize, family, weight, s);
        const offsetX =
          align === "center"
            ? Math.max(0, (item.contentWidth - lineW) * 0.5)
            : align === "right"
              ? Math.max(0, item.contentWidth - lineW)
              : 0;
        let penX = snapPx(contentX + offsetX);
        const baselineY =
          lines.length === 1 && item.contentHeight > capHeight
            ? snapPx(contentY + (item.contentHeight + capHeight) * 0.5)
            : snapPx(contentY + lineIdx * lineHeight + ascent);

        for (const ch of line) {
          const cp = ch.codePointAt(0);
          if (cp === undefined) continue;
          const g = atlas.getGlyph(cp, physFontSize, family, weight);
          if (g.width > 0 && g.height > 0) {
            pushInstance(
              clipRect,
              null,
              [
                snapPx(penX + g.bearingX / s),
                snapPx(baselineY - g.bearingY / s),
                g.width / s,
                g.height / s,
              ],
              [g.u0, g.v0, g.u1, g.v1],
              textColor,
              [0, 0, 0, 0],
              0,
              0,
              1,
            );
          }
          penX += g.advance / s;
        }
      }
    }

    // Focused input caret bar.
    if (node.kind === "input" && isFocused && inputState) {
      const fontSize = Math.max(6, style.fontSize ?? 14);
      const family = style.fontFamily ?? "sans";
      const weight = style.fontWeight ?? "normal";
      const prefix = (node.text ?? "").slice(0, inputState.caret);
      const [caretOffset] = atlas.measureText(prefix, fontSize, family, weight, s);
      const caretColor = applyOpacity(style.color ?? [1, 1, 1, 1], effectiveOpacity);
      const caretH = Math.min(item.contentHeight, Math.ceil(fontSize * 1.2));
      const caretY = snapPx(contentY + Math.max(0, (item.contentHeight - caretH) * 0.5));
      pushInstance(
        clipRect,
        null,
        [snapPx(contentX + caretOffset), caretY, 1.5, caretH],
        [0, 0, 1, 1],
        caretColor,
        [0, 0, 0, 0],
        0,
        0,
        0,
      );
    }
  }

  return { data: new Float32Array(floats), batches, count, usesBackdropBlur };
}

/**
 * Creates the unified WebGPU instanced UI renderer and its `icicle.ui.render` Render Feature,
 * including real-time 2-pass GPU frosted-glass backdrop blur, SDF vector strokes, and shadows.
 */
export function createUiRenderer({
  session,
  views,
  atlas = new GlyphAtlas(),
  surfaceFor,
  windowTextures,
}: UiRendererOptions): UiRenderer {
  const { device } = session;

  const sampler = device.createSampler({
    label: "icicle.ui.sampler",
    magFilter: "linear",
    minFilter: "linear",
    addressModeU: "clamp-to-edge",
    addressModeV: "clamp-to-edge",
  });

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
      { binding: 2, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: "float" } },
      { binding: 3, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: "float" } },
      { binding: 4, visibility: GPUShaderStage.FRAGMENT, sampler: { type: "filtering" } },
      { binding: 5, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: "float" } },
    ],
  });
  const pipelineLayout = device.createPipelineLayout({
    label: "icicle.ui.pipelineLayout",
    bindGroupLayouts: [bindGroupLayout],
  });

  const blurBindGroupLayout = device.createBindGroupLayout({
    label: "icicle.ui.blurLayout",
    entries: [
      { binding: 0, visibility: GPUShaderStage.FRAGMENT, buffer: { type: "uniform" } },
      { binding: 1, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: "float" } },
      { binding: 2, visibility: GPUShaderStage.FRAGMENT, sampler: { type: "filtering" } },
    ],
  });
  const blurPipelineLayout = device.createPipelineLayout({
    label: "icicle.ui.blurPipelineLayout",
    bindGroupLayouts: [blurBindGroupLayout],
  });

  function uiPipelineFor(format: GPUTextureFormat) {
    const decodeSrgb = format.endsWith("-srgb") || format === "rgba16float";
    return session.pipelines.render(`icicle.ui.render/${format}`, {
      shader: () => uiShader,
      descriptor: {
        label: `icicle.ui.render/${format}`,
        layout: pipelineLayout,
        vertex: { entryPoint: "vs" },
        fragment: {
          entryPoint: "fs",
          targets: [{ format, blend: { color: premulOver, alpha: premulOver } }],
          constants: { decode_srgb: Number(decodeSrgb) },
        },
      },
    });
  }

  function blurPipelineFor(format: GPUTextureFormat) {
    return session.pipelines.render(`icicle.ui.blur/${format}`, {
      shader: () => uiBlurShader,
      descriptor: {
        label: `icicle.ui.blur/${format}`,
        layout: blurPipelineLayout,
        vertex: { entryPoint: "vs" },
        fragment: {
          entryPoint: "fs",
          targets: [{ format }],
        },
      },
    });
  }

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

      const uiScale = Math.max(0.5, Math.min(2.5, surface.tree.scale || 1));
      const logicalW = Math.max(1, Math.round(vw / uiScale));
      const logicalH = Math.max(1, Math.round(vh / uiScale));
      const scaleX = vw / logicalW;
      const scaleY = vh / logicalH;

      const built = buildUiInstances(
        surface,
        atlas,
        logicalW,
        logicalH,
        view.clearColor,
        uiScale,
        windowTextures,
      );
      const wantSeparate = Boolean(surface.separateOutput || surface.publishOverlay);
      const canBlurBackdrop =
        built.usesBackdropBlur &&
        !wantSeparate &&
        (view.target.usage & GPUTextureUsage.COPY_SRC) !== 0 &&
        view.target.width > 0 &&
        view.target.height > 0;

      const uniformBuf = graph.createBuffer("uiUniform", { size: 32 });
      const instanceBuf = graph.createBuffer("uiInstances", {
        size: Math.max(INSTANCE_BYTES, built.count * INSTANCE_BYTES),
      });
      const uniformData = new Float32Array([
        0,
        0,
        logicalW,
        logicalH,
        canBlurBackdrop ? 1 : 0,
        uiScale,
        0,
        0,
      ]);

      graph.copyPass(
        "uiUpload",
        {
          writes: [
            [uniformBuf, "copy-dst"],
            [instanceBuf, "copy-dst"],
          ],
        },
        (_, r) => {
          device.queue.writeBuffer(r.buffer(uniformBuf), 0, uniformData);
          if (built.data.byteLength > 0) {
            device.queue.writeBuffer(
              r.buffer(instanceBuf),
              0,
              built.data.buffer,
              built.data.byteOffset,
              built.data.byteLength,
            );
          }
        },
      );

      const targetFormat = view.target.format;
      let blurredBackdrop: Optional<GraphTexture>;

      if (canBlurBackdrop) {
        const blurFormat: GPUTextureFormat = targetFormat.endsWith("-srgb")
          ? "rgba8unorm-srgb"
          : "rgba8unorm";
        const blurW = Math.max(1, Math.ceil(view.target.width / 4));
        const blurH = Math.max(1, Math.ceil(view.target.height / 4));
        const backdropSrc = graph.createTexture("uiBackdropSrc", {
          format: targetFormat,
          size: [view.target.width, view.target.height],
        });
        const blurTmp = graph.createTexture("uiBackdropBlurH", {
          format: blurFormat,
          size: [blurW, blurH],
        });
        const blurOut = graph.createTexture("uiBackdropBlurV", {
          format: blurFormat,
          size: [blurW, blurH],
        });
        const blurBufH = graph.createBuffer("uiBlurUniformH", { size: 16 });
        const blurBufV = graph.createBuffer("uiBlurUniformV", { size: 16 });

        graph.copyPass(
          "uiBackdropCopy",
          {
            reads: [[context.target, "copy-src"]],
            writes: [
              [backdropSrc, "copy-dst"],
              [blurBufH, "copy-dst"],
              [blurBufV, "copy-dst"],
            ],
          },
          (encoder, r) => {
            encoder.copyTextureToTexture(
              { texture: r.texture(context.target) },
              { texture: r.texture(backdropSrc) },
              [view.target.width, view.target.height],
            );
            device.queue.writeBuffer(
              r.buffer(blurBufH),
              0,
              new Float32Array([1.5 / blurW, 0, 0, 0]),
            );
            device.queue.writeBuffer(
              r.buffer(blurBufV),
              0,
              new Float32Array([0, 1.5 / blurH, 0, 0]),
            );
          },
        );

        const blurPipe = blurPipelineFor(blurFormat);
        graph.rasterPass(
          "uiBlurH",
          {
            color: [blurTmp],
            reads: [
              [blurBufH, "uniform"],
              [backdropSrc, "sampled"],
            ],
          },
          (pass, r) => {
            if (!blurPipe.pipeline) return;
            pass.setViewport(0, 0, blurW, blurH, 0, 1);
            pass.setPipeline(blurPipe.pipeline);
            pass.setBindGroup(
              0,
              device.createBindGroup({
                layout: blurBindGroupLayout,
                entries: [
                  { binding: 0, resource: { buffer: r.buffer(blurBufH) } },
                  { binding: 1, resource: r.texture(backdropSrc).createView() },
                  { binding: 2, resource: sampler },
                ],
              }),
            );
            pass.draw(3);
          },
        );

        graph.rasterPass(
          "uiBlurV",
          {
            color: [blurOut],
            reads: [
              [blurBufV, "uniform"],
              [blurTmp, "sampled"],
            ],
          },
          (pass, r) => {
            if (!blurPipe.pipeline) return;
            pass.setViewport(0, 0, blurW, blurH, 0, 1);
            pass.setPipeline(blurPipe.pipeline);
            pass.setBindGroup(
              0,
              device.createBindGroup({
                layout: blurBindGroupLayout,
                entries: [
                  { binding: 0, resource: { buffer: r.buffer(blurBufV) } },
                  { binding: 1, resource: r.texture(blurTmp).createView() },
                  { binding: 2, resource: sampler },
                ],
              }),
            );
            pass.draw(3);
          },
        );

        blurredBackdrop = blurOut;
      }

      const glyphGpuTex = atlas.syncTexture(device);
      const glyphView = glyphGpuTex.createView();

      const encodeDraws = (
        pass: GPURenderPassEncoder,
        resources: {
          buffer(h: typeof uniformBuf): GPUBuffer;
          texture(h: GraphTexture): GPUTexture;
        },
        cached: ReturnType<typeof uiPipelineFor>,
        originX: number,
        originY: number,
        backdropHandle?: GraphTexture,
      ): void => {
        const { pipeline } = cached;
        if (!pipeline || built.batches.length === 0) return;
        pass.setViewport(originX, originY, vw, vh, 0, 1);
        pass.setPipeline(pipeline);
        const uBuf = resources.buffer(uniformBuf);
        const iBuf = resources.buffer(instanceBuf);
        const backdropView = backdropHandle
          ? resources.texture(backdropHandle).createView()
          : whiteView;
        const groups = new Map<Nullable<GPUTexture>, GPUBindGroup>();
        const groupFor = (tex: Nullable<GPUTexture>): GPUBindGroup => {
          let g = groups.get(tex);
          if (!g) {
            g = device.createBindGroup({
              layout: bindGroupLayout,
              entries: [
                { binding: 0, resource: { buffer: uBuf } },
                { binding: 1, resource: { buffer: iBuf } },
                { binding: 2, resource: glyphView },
                { binding: 3, resource: tex ? tex.createView() : whiteView },
                { binding: 4, resource: sampler },
                { binding: 5, resource: backdropView },
              ],
            });
            groups.set(tex, g);
          }
          return g;
        };

        for (const batch of built.batches) {
          let sx = Math.floor(originX);
          let sy = Math.floor(originY);
          let sw = Math.floor(vw);
          let sh = Math.floor(vh);
          if (batch.scissor !== null) {
            const x0 = Math.max(originX, Math.floor(originX + batch.scissor.x * scaleX));
            const y0 = Math.max(originY, Math.floor(originY + batch.scissor.y * scaleY));
            const x1 = Math.min(
              originX + vw,
              Math.ceil(originX + (batch.scissor.x + batch.scissor.width) * scaleX),
            );
            const y1 = Math.min(
              originY + vh,
              Math.ceil(originY + (batch.scissor.y + batch.scissor.height) * scaleY),
            );
            sx = x0;
            sy = y0;
            sw = Math.max(0, x1 - x0);
            sh = Math.max(0, y1 - y0);
          }
          if (sw === 0 || sh === 0) continue;
          pass.setScissorRect(sx, sy, sw, sh);
          pass.setBindGroup(0, groupFor(batch.texture));
          pass.draw(6, batch.count, 0, batch.first);
        }
      };

      if (wantSeparate) {
        const overlayFormat = surface.separateOutput?.format ?? targetFormat;
        const overlayPipe = uiPipelineFor(overlayFormat);
        const overlay = graph.createTexture("uiOverlay", {
          format: overlayFormat,
          size: [vw, vh],
          clear: [0, 0, 0, 0],
        });
        graph.rasterPass(
          "uiOverlay",
          {
            color: [overlay],
            reads: [
              [uniformBuf, "uniform"],
              [instanceBuf, "storage"],
            ],
          },
          (pass, resources) => encodeDraws(pass, resources, overlayPipe, 0, 0),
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
      graph.rasterPass(
        "uiDraw",
        {
          color: [context.target],
          reads: [
            [uniformBuf, "uniform"],
            [instanceBuf, "storage"],
            ...(blurredBackdrop ? ([[blurredBackdrop, "sampled"]] as const) : []),
          ],
        },
        (pass, resources) => encodeDraws(pass, resources, targetPipe, vx, vy, blurredBackdrop),
      );
    },
  };

  return {
    atlas,
    feature,
    destroy() {
      whiteTex.destroy();
      atlas.destroy();
    },
  };
}
