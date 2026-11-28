import type { Nullable, Optional } from "@icicle-engine/core";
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
  viewport: vec4f, // x, y, width, height
}

struct UiInstance {
  rect: vec4f,         // kind 0..3,5: x, y, w, h; kind 4 (vector capsule): x0, y0, x1, y1
  uv_rect: vec4f,      // u0, v0, u1, v1
  color: vec4f,        // sRGB RGBA
  border_color: vec4f, // sRGB RGBA
  params: vec4f,       // x: radius or strokeWidth, y: borderWidth, z: kind (0=rect,1=glyph,2=tex,3=9slice,4=line,5=shadow), w: topHighlight
  nine_slice: vec4f,   // left, top, right, bottom (px)
  tex_size: vec4f,     // texW, texH, shadowBlur, shadowOffsetY
}

@group(0) @binding(0) var<uniform> u_view: UiUniforms;
@group(0) @binding(1) var<storage, read> instances: array<UiInstance>;
@group(0) @binding(2) var glyph_tex: texture_2d<f32>;
@group(0) @binding(3) var icon_tex: texture_2d<f32>;
@group(0) @binding(4) var ui_sampler: sampler;

struct Varyings {
  @builtin(position) position: vec4f,
  @location(0) local_pos: vec2f,
  @location(1) uv: vec2f,
  @location(2) @interpolate(flat) idx: u32,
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
    // Vector line segment capsule from rect.xy to rect.zw with stroke width params.x.
    let pad = inst.params.x * 0.5 + 2.0;
    let bmin = min(inst.rect.xy, inst.rect.zw) - vec2f(pad);
    let bmax = max(inst.rect.xy, inst.rect.zw) + vec2f(pad);
    px = mix(bmin, bmax, c);
    local_pos = px;
  } else if (kind == 5u) {
    // Soft analytical rounded-box drop shadow expanded by shadowBlur.
    let blur = max(inst.tex_size.z, 1.0);
    let bmin = inst.rect.xy - vec2f(blur) + vec2f(0.0, inst.tex_size.w);
    let bmax = inst.rect.xy + inst.rect.zw + vec2f(blur) + vec2f(0.0, inst.tex_size.w);
    px = mix(bmin, bmax, c);
    local_pos = px - (inst.rect.xy + vec2f(0.0, inst.tex_size.w));
  } else {
    px = inst.rect.xy + c * inst.rect.zw;
    local_pos = c * inst.rect.zw;
  }

  let ndc = vec2f(
    (px.x / max(u_view.viewport.z, 1.0)) * 2.0 - 1.0,
    1.0 - (px.y / max(u_view.viewport.w, 1.0)) * 2.0,
  );
  let uv = mix(inst.uv_rect.xy, inst.uv_rect.zw, c);
  return Varyings(vec4f(ndc, 0.0, 1.0), local_pos, uv, i);
}

fn srgb_to_linear(c: vec3f) -> vec3f {
  return select(pow((c + 0.055) / 1.055, vec3f(2.4)), c / 12.92, c <= vec3f(0.04045));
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
  let aa = max(fwidth(box_d), 0.5);
  var out_color = vec4f(0.0);

  if (kind == 1u) {
    // Glyph atlas single-channel alpha tinted by inst.color.
    let cov = textureSampleLevel(glyph_tex, ui_sampler, in.uv, 0.0).r;
    if (cov <= 0.002) {
      discard;
    }
    out_color = vec4f(inst.color.rgb, inst.color.a * cov);
  } else if (kind == 4u) {
    // Anti-aliased vector capsule line segment.
    let d = sd_segment(in.local_pos, inst.rect.xy, inst.rect.zw) - inst.params.x * 0.5;
    let cov = 1.0 - smoothstep(-0.65, 0.65, d);
    if (cov <= 0.002) {
      discard;
    }
    out_color = vec4f(inst.color.rgb, inst.color.a * cov);
  } else if (kind == 5u) {
    // Soft drop shadow around rounded box.
    let blur = max(inst.tex_size.z, 1.0);
    let t = clamp(1.0 - (box_d + blur * 0.15) / blur, 0.0, 1.0);
    let cov = t * t * (3.0 - 2.0 * t);
    if (cov <= 0.002) {
      discard;
    }
    out_color = vec4f(inst.color.rgb, inst.color.a * cov);
  } else {
    let fill_cov = 1.0 - smoothstep(-aa, aa, box_d);
    if (fill_cov <= 0.001) {
      discard;
    }

    if (kind == 2u) {
      let tex = textureSampleLevel(icon_tex, ui_sampler, in.uv, 0.0);
      out_color = vec4f(tex.rgb * inst.color.rgb, tex.a * inst.color.a * fill_cov);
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
        // Subtle 1px studio top-edge specular highlight + gentle vertical surface lift.
        let top_band = 1.0 - smoothstep(0.0, 2.0, in.local_pos.y);
        let grad = (1.0 - clamp(in.local_pos.y / max(inst.rect.w, 1.0), 0.0, 1.0)) * 0.35;
        fill_rgb = clamp(fill_rgb + vec3f(sheen * (top_band * 0.65 + grad * 0.25)), vec3f(0.0), vec3f(1.0));
      }
      let bw = inst.params.y;
      if (bw > 0.0 && inst.border_color.a > 0.0) {
        let inner_cov = 1.0 - smoothstep(-aa, aa, box_d + bw);
        let border_mix = clamp(fill_cov - inner_cov, 0.0, 1.0);
        let fill_a = inst.color.a * inner_cov;
        let border_a = inst.border_color.a * border_mix;
        let total_a = fill_a + border_a;
        let rgb = select(
          vec3f(0.0),
          (fill_rgb * fill_a + inst.border_color.rgb * border_a) / total_a,
          total_a > 0.0001,
        );
        out_color = vec4f(rgb, total_a);
      } else {
        out_color = vec4f(fill_rgb, inst.color.a * fill_cov);
      }
    }
  }

  let rgb = select(out_color.rgb, srgb_to_linear(out_color.rgb), decode_srgb);
  return vec4f(rgb * out_color.a, out_color.a);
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
): { readonly data: Float32Array; readonly batches: readonly DrawBatch[]; readonly count: number } {
  surface.tree.setViewport(viewportW, viewportH);
  const paintList = surface.tree.layout((text, fontSize, family, weight) =>
    atlas.measureText(text, fontSize, family, weight),
  );
  const ctrl = surface.controller;
  const inputState = ctrl?.state;

  const floats: number[] = [];
  const batches: DrawBatch[] = [];
  let count = 0;

  const pushInstance = (
    scissor: Nullable<LayoutRect>,
    texture: Nullable<GPUTexture>,
    rect: readonly [number, number, number, number],
    uv: readonly [number, number, number, number],
    color: UiColor,
    borderColor: UiColor,
    radius: number,
    borderWidth: number,
    kind: 0 | 1 | 2 | 3 | 4 | 5,
    nineSlice: readonly [number, number, number, number] = [0, 0, 0, 0],
    texSize: readonly [number, number, number, number] = [1, 1, 0, 0],
    topHighlight = 0,
  ): void => {
    if (kind !== 4 && (rect[2] <= 0 || rect[3] <= 0)) return;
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

    if (node.kind === "image" && node.texture) {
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
    } else if (bg || borderWidth > 0) {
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
        [1, 1, 0, 0],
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

    // Render baseline-aligned, integer-pixel-snapped text for text, button, or input nodes.
    const rawText = ctrl ? ctrl.displayTextFor(node) : (node.text ?? "");
    const displayText = rawText.length > 0 ? rawText : (node.placeholder ?? "");
    const usingPlaceholder = rawText.length === 0 && (node.placeholder?.length ?? 0) > 0;
    if (
      (node.kind === "text" || node.kind === "button" || node.kind === "input") &&
      displayText.length > 0
    ) {
      const fontSize = Math.max(6, Math.round(style.fontSize ?? 14));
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
      const refGlyph = atlas.getGlyph(0x48, fontSize, family, weight); // 'H' for optical cap height & ascent
      const ascent = refGlyph.ascent;
      const capHeight = refGlyph.bearingY > 0 ? refGlyph.bearingY : Math.round(fontSize * 0.72);
      const lines = displayText.split("\n");
      const align = style.textAlign ?? "left";

      for (let lineIdx = 0; lineIdx < lines.length; lineIdx++) {
        const line = lines[lineIdx] as string;
        const [lineW] = align === "left" ? [0] : atlas.measureText(line, fontSize, family, weight);
        const offsetX =
          align === "center"
            ? Math.max(0, Math.floor((item.contentWidth - lineW) * 0.5))
            : align === "right"
              ? Math.max(0, Math.floor(item.contentWidth - lineW))
              : 0;
        let penX = Math.round(contentX + offsetX);
        // Optical single-line vertical centering using true cap height; top-aligned multi-line flow.
        const baselineY =
          lines.length === 1 && item.contentHeight > capHeight
            ? Math.round(contentY + (item.contentHeight + capHeight) * 0.5)
            : Math.round(contentY + lineIdx * lineHeight + ascent);

        for (const ch of line) {
          const cp = ch.codePointAt(0);
          if (cp === undefined) continue;
          const g = atlas.getGlyph(cp, fontSize, family, weight);
          if (g.width > 0 && g.height > 0) {
            pushInstance(
              clipRect,
              null,
              [
                Math.round(penX + g.bearingX),
                Math.round(baselineY - g.bearingY),
                g.width,
                g.height,
              ],
              [g.u0, g.v0, g.u1, g.v1],
              textColor,
              [0, 0, 0, 0],
              0,
              0,
              1,
            );
          }
          penX += g.advance;
        }
      }
    }

    // Focused input caret bar.
    if (node.kind === "input" && isFocused && inputState) {
      const fontSize = Math.max(6, Math.round(style.fontSize ?? 14));
      const family = style.fontFamily ?? "sans";
      const weight = style.fontWeight ?? "normal";
      const prefix = (node.text ?? "").slice(0, inputState.caret);
      const [caretOffset] = atlas.measureText(prefix, fontSize, family, weight);
      const caretColor = applyOpacity(style.color ?? [1, 1, 1, 1], effectiveOpacity);
      const caretH = Math.min(item.contentHeight, Math.ceil(fontSize * 1.2));
      const caretY = Math.round(contentY + Math.max(0, (item.contentHeight - caretH) * 0.5));
      pushInstance(
        clipRect,
        null,
        [Math.round(contentX + caretOffset), caretY, 1.5, caretH],
        [0, 0, 1, 1],
        caretColor,
        [0, 0, 0, 0],
        0,
        0,
        0,
      );
    }
  }

  return { data: new Float32Array(floats), batches, count };
}

/**
 * Creates the unified WebGPU instanced UI renderer and its `icicle.ui.render` Render Feature.
 */
export function createUiRenderer({
  session,
  views,
  atlas = new GlyphAtlas(),
  surfaceFor,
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
      { binding: 0, visibility: GPUShaderStage.VERTEX, buffer: { type: "uniform" } },
      {
        binding: 1,
        visibility: GPUShaderStage.VERTEX | GPUShaderStage.FRAGMENT,
        buffer: { type: "read-only-storage" },
      },
      { binding: 2, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: "float" } },
      { binding: 3, visibility: GPUShaderStage.FRAGMENT, texture: { sampleType: "float" } },
      { binding: 4, visibility: GPUShaderStage.FRAGMENT, sampler: { type: "filtering" } },
    ],
  });
  const pipelineLayout = device.createPipelineLayout({
    label: "icicle.ui.pipelineLayout",
    bindGroupLayouts: [bindGroupLayout],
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

      const built = buildUiInstances(surface, atlas, vw, vh, view.clearColor);
      const uniformBuf = graph.createBuffer("uiUniform", { size: 16 });
      const instanceBuf = graph.createBuffer("uiInstances", {
        size: Math.max(INSTANCE_BYTES, built.count * INSTANCE_BYTES),
      });
      const uniformData = new Float32Array([vx, vy, vw, vh]);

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

      const glyphGpuTex = atlas.syncTexture(device);
      const glyphView = glyphGpuTex.createView();
      const targetFormat = view.target.format;

      const encodeDraws = (
        pass: GPURenderPassEncoder,
        resources: { buffer(h: typeof uniformBuf): GPUBuffer },
        cached: ReturnType<typeof uiPipelineFor>,
        originX: number,
        originY: number,
      ): void => {
        const { pipeline } = cached;
        if (!pipeline || built.batches.length === 0) return;
        pass.setViewport(originX, originY, vw, vh, 0, 1);
        pass.setPipeline(pipeline);
        const uBuf = resources.buffer(uniformBuf);
        const iBuf = resources.buffer(instanceBuf);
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
            const x0 = Math.max(originX, Math.floor(originX + batch.scissor.x));
            const y0 = Math.max(originY, Math.floor(originY + batch.scissor.y));
            const x1 = Math.min(
              originX + vw,
              Math.ceil(originX + batch.scissor.x + batch.scissor.width),
            );
            const y1 = Math.min(
              originY + vh,
              Math.ceil(originY + batch.scissor.y + batch.scissor.height),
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

      const wantSeparate = Boolean(surface.separateOutput || surface.publishOverlay);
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
          ],
        },
        (pass, resources) => encodeDraws(pass, resources, targetPipe, vx, vy),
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
