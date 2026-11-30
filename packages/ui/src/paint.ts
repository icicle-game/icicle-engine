import type { Nullable, Optional } from "@icicle-engine/core";
import { toOklab } from "./tokens/color.ts";
import type { UiColor } from "./ui-tree.ts";

/** A rectangle in device pixels: x, y, width, height. */
export type DeviceRect = readonly [number, number, number, number];

/**
 * Logical box to device pixels at scale `s`: each edge rounds on its own, so boxes that share a
 * logical edge share a device edge; a positive logical size never rounds below one device pixel.
 */
export function snapRect(x: number, y: number, w: number, h: number, s: number): DeviceRect {
  const x0 = Math.round(x * s);
  const y0 = Math.round(y * s);
  const dw = Math.round((x + w) * s) - x0;
  const dh = Math.round((y + h) * s) - y0;
  return [x0, y0, w > 0 ? Math.max(1, dw) : 0, h > 0 ? Math.max(1, dh) : 0];
}

/** Logical stroke, border or line width to whole device pixels, halves toward zero, at least 1. */
export function snapStroke(w: number, s: number): number {
  return w === 0 ? 0 : Math.max(1, Math.ceil(w * s - 0.5));
}

/**
 * A logical line to device pixels for a `width`-device-pixel stroke: an axis-aligned line puts
 * its center on a pixel center when the width is odd and on a pixel edge when even.
 */
export function snapLine(
  [x0, y0]: readonly [number, number],
  [x1, y1]: readonly [number, number],
  width: number,
  s: number,
): readonly [DevicePoint, DevicePoint] {
  const across = (v: number) =>
    width % 2 === 1 ? Math.round(v * s - 0.5) + 0.5 : Math.round(v * s);
  if (y0 === y1) {
    const y = across(y0);
    return [
      [Math.round(x0 * s), y],
      [Math.round(x1 * s), y],
    ];
  }
  if (x0 === x1) {
    const x = across(x0);
    return [
      [x, Math.round(y0 * s)],
      [x, Math.round(y1 * s)],
    ];
  }
  return [
    [x0 * s, y0 * s],
    [x1 * s, y1 * s],
  ];
}

/** Corner radii: top-left, top-right, bottom-right, bottom-left. */
export type Radii = readonly [number, number, number, number];

/**
 * Shrinks radii that overlap along a side all by the same factor (CSS), then limits each to half
 * the shorter side.
 */
export function fitRadii(radii: Radii, w: number, h: number): Radii {
  const [tl, tr, br, bl] = radii;
  const fit = (side: number, a: number, b: number) => (a + b > side ? side / (a + b) : 1);
  const f = Math.min(fit(w, tl, tr), fit(w, bl, br), fit(h, tl, bl), fit(h, tr, br));
  const cap = Math.min(w, h) / 2;
  return [
    Math.min(tl * f, cap),
    Math.min(tr * f, cap),
    Math.min(br * f, cap),
    Math.min(bl * f, cap),
  ];
}

/** A clip in device pixels: the rectangle and its corner radii. */
export interface UiClip {
  readonly rect: DeviceRect;
  readonly radii: Radii;
}

/**
 * `rect` with `radii` inside `parent`: the rectangles intersect exactly, and each corner takes the
 * largest radius among the clips whose same corner lands on it (within half a device pixel).
 */
export function intersectClip(parent: Optional<UiClip>, rect: DeviceRect, radii: Radii): UiClip {
  if (parent === undefined) return { rect, radii };
  const edges = ([x, y, w, h]: DeviceRect) => [x, y, x + w, y + h];
  const a = edges(parent.rect);
  const b = edges(rect);
  const e = a.map((v, i) => (i < 2 ? Math.max(v, b[i] as number) : Math.min(v, b[i] as number)));
  const [x0, y0, x1, y1] = e as [number, number, number, number];
  // Corner i (tl, tr, br, bl) sits at edges[CX[i]], edges[CY[i]].
  const on = (c: number[], i: number) =>
    Math.abs((c[CX[i] as number] as number) - (e[CX[i] as number] as number)) <= 0.5 &&
    Math.abs((c[CY[i] as number] as number) - (e[CY[i] as number] as number)) <= 0.5;
  const radius = (i: number) =>
    Math.max(on(a, i) ? (parent.radii[i] as number) : 0, on(b, i) ? (radii[i] as number) : 0);
  return {
    rect: [x0, y0, Math.max(0, x1 - x0), Math.max(0, y1 - y0)],
    radii: [radius(0), radius(1), radius(2), radius(3)],
  };
}

/** The box an outline of `width` drawn `offset` outside `rect` occupies, as a border-only rect. */
export function outlineRect(rect: DeviceRect, radii: Radii, width: number, offset: number): UiClip {
  const d = offset + width;
  const [x, y, w, h] = rect;
  return {
    rect: [x - d, y - d, w + 2 * d, h + 2 * d],
    radii: [grow(radii[0], d), grow(radii[1], d), grow(radii[2], d), grow(radii[3], d)],
  };
}

const grow = (r: number, d: number) => (r > 0 ? Math.max(0, r + d) : 0);
const shrink = (r: number, d: number) => Math.max(0, r - d);

/** A CSS `box-shadow` layer in logical pixels; `blur` is twice the Gaussian's sigma. */
export interface UiShadow {
  readonly x: number;
  readonly y: number;
  readonly blur: number;
  readonly spread: number;
  readonly color: UiColor;
  readonly inset?: Optional<boolean>;
}

/** A gradient color stop; `offset` runs from 0 to 1 along the gradient. */
export interface UiColorStop {
  readonly offset: number;
  readonly color: UiColor;
}

/**
 * A gradient fill, interpolated in Oklab unless `space` is `"srgb"`. A linear gradient's `angle`
 * is in degrees, CSS style (0 points up, 90 right); a radial one's `center` and `radius` are
 * fractions of the box.
 */
export type UiGradient =
  | {
      readonly kind: "linear";
      readonly angle: number;
      readonly stops: readonly UiColorStop[];
      readonly space?: Optional<"oklab" | "srgb">;
    }
  | {
      readonly kind: "radial";
      readonly center: readonly [number, number];
      readonly radius: readonly [number, number];
      readonly stops: readonly UiColorStop[];
      readonly space?: Optional<"oklab" | "srgb">;
    };

/** A shadow layer in device pixels. */
export interface DeviceShadow extends UiShadow {
  readonly inset: boolean;
}

/** A shadow to device pixels at scale `s`: offset and spread round to whole pixels, blur does not. */
export function snapShadow(shadow: UiShadow, s: number): DeviceShadow {
  return {
    x: Math.round(shadow.x * s),
    y: Math.round(shadow.y * s),
    blur: shadow.blur * s,
    spread: Math.round(shadow.spread * s),
    color: shadow.color,
    inset: shadow.inset ?? false,
  };
}

const CX = [0, 2, 2, 0];
const CY = [1, 1, 3, 3];

/** Side widths: top, right, bottom, left. */
export type Sides = readonly [number, number, number, number];

export type DevicePoint = readonly [number, number];

/** What the shader draws for an instance, in the low byte of slot `f.x`. */
export const UiPrimitive = {
  rect: 0,
  glyph: 1,
  image: 2,
  shadow: 3,
  segment: 4,
  bezier: 5,
  backdrop: 6,
} as const;

/** Image instance flags. */
export const UiImageFlag = { nearest: 1, opaque: 2, nineSlice: 4 } as const;

/** One instance is 8 `vec4f` slots, a to h; slot f holds integers. */
export const UI_INSTANCE_BYTES = 128;
const FLOATS = UI_INSTANCE_BYTES / 4;
const CLIP_FLOATS = 8;
const STOP_FLOATS = 8;
const MAX_STOPS = 16;

/**
 * Slot g of a gradient rect in device pixels: a linear gradient's start and end points, on the
 * line through the box center at the CSS angle and as long as the box's projection onto it; a
 * radial one's center and radii.
 */
function gradientGeometry([x, y, w, h]: DeviceRect, gradient: UiGradient): Sides {
  if (gradient.kind === "radial") {
    const [cx, cy] = gradient.center;
    const [rx, ry] = gradient.radius;
    return [x + cx * w, y + cy * h, rx * w, ry * h];
  }
  const a = (gradient.angle * Math.PI) / 180;
  const dx = Math.sin(a);
  const dy = -Math.cos(a);
  const half = (Math.abs(w * dx) + Math.abs(h * dy)) / 2;
  const cx = x + w / 2;
  const cy = y + h / 2;
  return [cx - dx * half, cy - dy * half, cx + dx * half, cy + dy * half];
}

/** The union of a list's backdrop boxes, its largest blur radius and its first backdrop instance. */
export interface UiBackdropArea {
  readonly first: number;
  readonly rect: DeviceRect;
  readonly radius: number;
}

/**
 * The part of a `width` x `height` view the blur snapshot copies (the backdrops plus 3 sigma,
 * sigma being half the radius) and the dual-filter pyramid depth for the radius.
 */
export function backdropCapture(
  { rect: [x, y, w, h], radius }: UiBackdropArea,
  width: number,
  height: number,
): { readonly rect: DeviceRect; readonly levels: number } {
  const reach = 1.5 * radius;
  const x0 = Math.max(0, Math.floor(x - reach));
  const y0 = Math.max(0, Math.floor(y - reach));
  const x1 = Math.min(width, Math.ceil(x + w + reach));
  const y1 = Math.min(height, Math.ceil(y + h + reach));
  const levels = Math.min(6, Math.max(1, Math.ceil(Math.log2(radius / 2))));
  return { rect: [x0, y0, Math.max(0, x1 - x0), Math.max(0, y1 - y0)], levels };
}

/** A run of instances drawn with one draw call; `texture` is the image every image in it samples. */
export interface UiBatch {
  readonly first: number;
  count: number;
  texture: Nullable<GPUTexture>;
}

const ZERO = [0, 0, 0, 0] as const;
const UNIT_UV = [0, 0, 1, 1] as const;
const WHITE: UiColor = [1, 1, 1, 1];

export interface UiImageInstance {
  readonly radii?: Optional<Radii>;
  /** u0, v0, u1, v1. */
  readonly uv?: Optional<Sides>;
  readonly tint?: Optional<UiColor>;
  readonly clip?: Optional<number>;
  /** `UiImageFlag`s. */
  readonly flags?: Optional<number>;
  /** Nine-slice insets in texels: top, right, bottom, left. */
  readonly nineSlice?: Optional<Sides>;
  /** The texels `uv` spans, which the nine-slice insets are part of; the texture's size by default. */
  readonly size?: Optional<readonly [number, number]>;
}

/**
 * A Surface's instance stream in device pixels, written into buffers reused across frames, with
 * its clips and the draw batches that only break where the image texture changes.
 */
export class UiInstanceList {
  count = 0;
  clipCount = 1;
  readonly batches: UiBatch[] = [];
  /** Where this frame's backdrops are, if it has any. */
  backdropArea: Optional<UiBackdropArea>;
  #f32 = new Float32Array(FLOATS * 64);
  #u32 = new Uint32Array(this.#f32.buffer);
  #clips = new Float32Array(CLIP_FLOATS * 16);
  stopCount = 0;
  #stops = new Float32Array(STOP_FLOATS * 16);

  /** The used part of the instance buffer. */
  get instances(): Float32Array {
    return this.#f32.subarray(0, this.count * FLOATS);
  }

  /** The used part of the clip buffer; entry 0 is "no clip". */
  get clips(): Float32Array {
    return this.#clips.subarray(0, this.clipCount * CLIP_FLOATS);
  }

  reset(): void {
    this.backdropArea = undefined;
    this.count = 0;
    this.clipCount = 1;
    this.stopCount = 0;
    this.batches.length = 0;
  }

  /** Adds a clip and returns its index for instances to refer to. */
  clip({ rect: [x, y, w, h], radii }: UiClip): number {
    if ((this.clipCount + 1) * CLIP_FLOATS > this.#clips.length) {
      const grown = new Float32Array(this.#clips.length * 2);
      grown.set(this.#clips);
      this.#clips = grown;
    }
    this.#clips.set([x, y, x + w, y + h, ...radii], this.clipCount * CLIP_FLOATS);
    return this.clipCount++;
  }

  /** The used part of the gradient stop buffer: per stop a color slot, then its offset in x. */
  get stops(): Float32Array {
    return this.#stops.subarray(0, this.stopCount * STOP_FLOATS);
  }

  rect(
    box: DeviceRect,
    radii: Radii,
    fill: UiColor | UiGradient,
    clip = 0,
    border?: Optional<{ readonly widths: Sides; readonly color: UiColor }>,
  ): void {
    const gradient = "kind" in fill ? fill : undefined;
    const flags =
      gradient === undefined
        ? 0
        : (gradient.kind === "linear" ? 1 : 2) | (gradient.space === "srgb" ? 4 : 0) | 8;
    const i = this.#push(UiPrimitive.rect, flags, clip, null);
    this.#set(i, 0, box);
    this.#set(i, 1, radii);
    if (gradient) {
      this.#u32[i * FLOATS + 22] = this.stopCount;
      this.#u32[i * FLOATS + 23] = this.#addStops(gradient);
      this.#set(i, 6, gradientGeometry(box, gradient));
    } else {
      this.#set(i, 2, fill as UiColor);
    }
    if (border) {
      this.#set(i, 3, border.color);
      this.#set(i, 4, border.widths);
    }
  }

  /** A glyph's quad and its atlas uv: u0, v0, u1, v1. */
  glyph(box: DeviceRect, uv: Sides, color: UiColor, clip = 0, page = 0): void {
    const i = this.#push(UiPrimitive.glyph, 0, clip, null);
    this.#set(i, 0, box);
    this.#set(i, 2, color);
    this.#u32[i * FLOATS + 22] = page;
    this.#set(i, 6, uv);
  }

  /** `texture` sampled over `box`. */
  image(
    box: DeviceRect,
    texture: GPUTexture,
    {
      radii = ZERO,
      uv = UNIT_UV,
      tint = WHITE,
      clip = 0,
      flags = 0,
      nineSlice = ZERO,
      size = [texture.width, texture.height],
    }: UiImageInstance = {},
  ): void {
    const i = this.#push(UiPrimitive.image, flags, clip, texture);
    this.#set(i, 0, box);
    this.#set(i, 1, radii);
    this.#set(i, 2, tint);
    this.#set(i, 4, nineSlice);
    this.#set(i, 6, uv);
    this.#set(i, 7, [...size, 0, 0]);
  }

  /** A line from `p0` to `p1`, `width` device pixels wide, with round or flat caps. */
  segment(
    p0: DevicePoint,
    p1: DevicePoint,
    width: number,
    color: UiColor,
    clip = 0,
    round = true,
  ): void {
    const i = this.#push(UiPrimitive.segment, round ? 1 : 0, clip, null);
    this.#set(i, 0, [...p0, ...p1]);
    this.#set(i, 2, color);
    this.#set(i, 6, [width, 0, 0, 0]);
  }

  /** A quadratic Bezier stroke from `p0` through control `p1` to `p2`. */
  bezier(
    p0: DevicePoint,
    p1: DevicePoint,
    p2: DevicePoint,
    width: number,
    color: UiColor,
    clip = 0,
  ): void {
    const i = this.#push(UiPrimitive.bezier, 0, clip, null);
    this.#set(i, 0, [...p0, ...p2]);
    this.#set(i, 1, [...p1, 0, 0]);
    this.#set(i, 2, color);
    this.#set(i, 6, [width, 0, 0, 0]);
  }

  /**
   * A Gaussian-blurred shadow of the rounded `box` (a CSS `box-shadow` in device pixels). Slot d
   * holds the quad: 3 sigma past a drop shadow's shape, the box itself for an inset one.
   */
  shadow(box: DeviceRect, radii: Radii, shadow: DeviceShadow, clip = 0): void {
    const { x, y, blur, spread, color, inset } = shadow;
    const [bx, by, bw, bh] = box;
    const d = inset ? -spread : spread;
    const moved: DeviceRect = [
      bx - d + x,
      by - d + y,
      Math.max(0, bw + 2 * d),
      Math.max(0, bh + 2 * d),
    ];
    const movedRadii: Radii = inset
      ? [
          shrink(radii[0], spread),
          shrink(radii[1], spread),
          shrink(radii[2], spread),
          shrink(radii[3], spread),
        ]
      : [
          grow(radii[0], spread),
          grow(radii[1], spread),
          grow(radii[2], spread),
          grow(radii[3], spread),
        ];
    const sigma = blur / 2;
    const i = this.#push(UiPrimitive.shadow, inset ? 1 : 0, clip, null);
    // a/b: a drop shadow's blurred shape, or an inset one's box; e/g: the box a drop shadow cuts
    // out, or the hole an inset one blurs.
    this.#set(i, 0, inset ? box : moved);
    this.#set(i, 1, inset ? radii : movedRadii);
    this.#set(i, 2, color);
    const [mx, my, mw, mh] = moved;
    this.#set(i, 3, inset ? box : [mx - 3 * sigma, my - 3 * sigma, mw + 6 * sigma, mh + 6 * sigma]);
    this.#set(i, 4, inset ? moved : box);
    this.#set(i, 6, inset ? movedRadii : radii);
    this.#set(i, 7, [sigma, 0, 0, 0]);
  }

  /**
   * What is drawn behind the rounded box, blurred by `radius` device pixels. The first backdrop
   * of a list splits its draws: the blur snapshot is taken between them and serves every backdrop.
   */
  backdrop(box: DeviceRect, radii: Radii, radius: number, clip = 0, opacity = 1): void {
    const area = this.backdropArea;
    if (area === undefined) {
      this.backdropArea = { first: this.count, rect: box, radius };
    } else {
      const [ax, ay, aw, ah] = area.rect;
      const [bx, by, bw, bh] = box;
      const x = Math.min(ax, bx);
      const y = Math.min(ay, by);
      this.backdropArea = {
        first: area.first,
        rect: [x, y, Math.max(ax + aw, bx + bw) - x, Math.max(ay + ah, by + bh) - y],
        radius: Math.max(area.radius, radius),
      };
    }
    const i = this.#push(UiPrimitive.backdrop, 0, clip, null);
    this.#set(i, 0, box);
    this.#set(i, 1, radii);
    this.#set(i, 2, [0, 0, 0, opacity]);
  }

  /** Writes the stops premultiplied, in Oklab unless the gradient is sRGB; returns their count. */
  #addStops({ stops, space }: UiGradient): number {
    if (stops.length > MAX_STOPS) throw new Error(`a gradient takes at most ${MAX_STOPS} stops`);
    const end = (this.stopCount + stops.length) * STOP_FLOATS;
    if (end > this.#stops.length) {
      const grown = new Float32Array(Math.max(end, this.#stops.length * 2));
      grown.set(this.#stops);
      this.#stops = grown;
    }
    for (const { offset, color } of stops) {
      const [x, y, z, a] = space === "srgb" ? color : toOklab(color);
      this.#stops.set([x * a, y * a, z * a, a, offset, 0, 0, 0], this.stopCount * STOP_FLOATS);
      this.stopCount++;
    }
    return stops.length;
  }

  #push(kind: number, flags: number, clip: number, texture: Nullable<GPUTexture>): number {
    const i = this.count++;
    if (this.count * FLOATS > this.#f32.length) {
      const grown = new Float32Array(this.#f32.length * 2);
      grown.set(this.#f32);
      this.#f32 = grown;
      this.#u32 = new Uint32Array(grown.buffer);
    }
    this.#f32.fill(0, i * FLOATS, (i + 1) * FLOATS);
    this.#u32[i * FLOATS + 20] = kind | (flags << 8);
    this.#u32[i * FLOATS + 21] = clip;
    const last = this.batches[this.batches.length - 1];
    if (
      last &&
      i !== this.backdropArea?.first &&
      (texture === null || last.texture === null || last.texture === texture)
    ) {
      last.count++;
      last.texture ??= texture;
    } else {
      this.batches.push({ first: i, count: 1, texture });
    }
    return i;
  }

  #set(i: number, slot: number, values: readonly number[]): void {
    this.#f32.set(values, i * FLOATS + slot * 4);
  }
}
