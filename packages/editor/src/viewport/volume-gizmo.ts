import type { VolumeInfo } from "@icicle-engine/core";

/** Debug-draw primitive accepted by `render.debug_draw` without depending on `@icicle-engine/render`. */
export type VolumeDebugShape =
  | {
      readonly kind: "polyline";
      readonly points: number[][];
      readonly closed?: boolean;
      readonly width?: number;
      readonly color: number[];
      readonly depthTest: boolean;
    }
  | {
      readonly kind: "arc";
      readonly center: number[];
      readonly x: number[];
      readonly y: number[];
      readonly start?: number;
      readonly end?: number;
      readonly width?: number;
      readonly color: number[];
      readonly depthTest: boolean;
    };

const KIND_COLORS: readonly (readonly [string, readonly [number, number, number, number]])[] = [
  ["icicle.TriggerVolume", [0.15, 0.88, 0.45, 0.9]],
  ["icicle.KillVolume", [0.95, 0.22, 0.22, 0.9]],
  ["icicle.PostProcess", [0.72, 0.42, 0.96, 0.9]],
  ["icicle.SkyEnvironment", [0.58, 0.56, 0.98, 0.9]],
  ["icicle.PhysicsVolume", [0.22, 0.68, 0.98, 0.9]],
  ["icicle.BlockingVolume", [0.95, 0.62, 0.18, 0.9]],
  ["icicle.NavBoundsVolume", [0.15, 0.85, 0.85, 0.9]],
  ["icicle.NavModifierVolume", [0.98, 0.45, 0.2, 0.9]],
  ["icicle.AudioVolume", [0.95, 0.82, 0.22, 0.9]],
  ["icicle.LightmapImportanceVolume", [1.0, 0.92, 0.55, 0.95]],
];
const DEFAULT_COLOR: readonly [number, number, number, number] = [0.8, 0.86, 0.94, 0.8];
const TWO_PI = Math.PI * 2;

function colorFor(vol: VolumeInfo, selected: boolean, alphaScale = 1): number[] {
  const base = KIND_COLORS.find(([k]) => vol.kinds.includes(k))?.[1] ?? DEFAULT_COLOR;
  const enabledFactor = vol.enabled ? 1 : 0.35;
  const lift = selected ? 0.12 : 0;
  return [
    Math.min(1, base[0] + lift),
    Math.min(1, base[1] + lift),
    Math.min(1, base[2] + lift),
    Math.min(1, base[3] * enabledFactor * alphaScale),
  ];
}

interface Basis {
  readonly tx: number;
  readonly ty: number;
  readonly tz: number;
  readonly ux: readonly [number, number, number];
  readonly uy: readonly [number, number, number];
  readonly uz: readonly [number, number, number];
  readonly sx: number;
  readonly sy: number;
  readonly sz: number;
}

function basisOf(m: readonly number[]): Basis | undefined {
  const m0 = m[0] ?? 1;
  const m1 = m[1] ?? 0;
  const m2 = m[2] ?? 0;
  const m4 = m[4] ?? 0;
  const m5 = m[5] ?? 1;
  const m6 = m[6] ?? 0;
  const m8 = m[8] ?? 0;
  const m9 = m[9] ?? 0;
  const m10 = m[10] ?? 1;
  const sx = Math.hypot(m0, m4, m8);
  const sy = Math.hypot(m1, m5, m9);
  const sz = Math.hypot(m2, m6, m10);
  if (sx <= 1e-6 || sy <= 1e-6 || sz <= 1e-6) return undefined;
  return {
    tx: m[3] ?? 0,
    ty: m[7] ?? 0,
    tz: m[11] ?? 0,
    ux: [m0 / sx, m4 / sx, m8 / sx],
    uy: [m1 / sy, m5 / sy, m9 / sy],
    uz: [m2 / sz, m6 / sz, m10 / sz],
    sx,
    sy,
    sz,
  };
}

function pt(b: Basis, lx: number, ly: number, lz: number): number[] {
  return [
    b.tx + b.ux[0] * lx + b.uy[0] * ly + b.uz[0] * lz,
    b.ty + b.ux[1] * lx + b.uy[1] * ly + b.uz[1] * lz,
    b.tz + b.ux[2] * lx + b.uy[2] * ly + b.uz[2] * lz,
  ];
}

function scale3(v: readonly [number, number, number], s: number): number[] {
  return [v[0] * s, v[1] * s, v[2] * s];
}

function emitWireShape(
  out: VolumeDebugShape[],
  b: Basis,
  vol: VolumeInfo,
  expand: number,
  color: number[],
  width: number,
): void {
  if (vol.shape === "box") {
    const hx = Math.max(0, vol.halfExtents[0]) * b.sx + expand;
    const hy = Math.max(0, vol.halfExtents[1]) * b.sy + expand;
    const hz = Math.max(0, vol.halfExtents[2]) * b.sz + expand;
    const b00 = pt(b, -hx, -hy, -hz);
    const b10 = pt(b, hx, -hy, -hz);
    const b11 = pt(b, hx, -hy, hz);
    const b01 = pt(b, -hx, -hy, hz);
    const t00 = pt(b, -hx, hy, -hz);
    const t10 = pt(b, hx, hy, -hz);
    const t11 = pt(b, hx, hy, hz);
    const t01 = pt(b, -hx, hy, hz);
    out.push(
      {
        kind: "polyline",
        points: [b00, b10, b11, b01],
        closed: true,
        width,
        color,
        depthTest: true,
      },
      {
        kind: "polyline",
        points: [t00, t10, t11, t01],
        closed: true,
        width,
        color,
        depthTest: true,
      },
      { kind: "polyline", points: [b00, t00], width, color, depthTest: true },
      { kind: "polyline", points: [b10, t10], width, color, depthTest: true },
      { kind: "polyline", points: [b11, t11], width, color, depthTest: true },
      { kind: "polyline", points: [b01, t01], width, color, depthTest: true },
    );
    return;
  }

  if (vol.shape === "sphere") {
    const rx = Math.max(0, vol.radius) * b.sx + expand;
    const ry = Math.max(0, vol.radius) * b.sy + expand;
    const rz = Math.max(0, vol.radius) * b.sz + expand;
    const center = [b.tx, b.ty, b.tz];
    const ax = scale3(b.ux, rx);
    const ay = scale3(b.uy, ry);
    const az = scale3(b.uz, rz);
    out.push(
      { kind: "arc", center, x: ax, y: ay, start: 0, end: TWO_PI, width, color, depthTest: true },
      { kind: "arc", center, x: ax, y: az, start: 0, end: TWO_PI, width, color, depthTest: true },
      { kind: "arc", center, x: az, y: ay, start: 0, end: TWO_PI, width, color, depthTest: true },
    );
    return;
  }

  // Y-axis capsule: top/bottom equator rings, two vertical meridian loops, and four cylinder struts.
  const r = Math.max(0, vol.radius) * Math.max(b.sx, b.sz) + expand;
  const hh = Math.max(0, vol.halfHeight) * b.sy;
  const topC = pt(b, 0, hh, 0);
  const botC = pt(b, 0, -hh, 0);
  const ax = scale3(b.ux, r);
  const ay = scale3(b.uy, r);
  const az = scale3(b.uz, r);
  out.push(
    {
      kind: "arc",
      center: topC,
      x: ax,
      y: az,
      start: 0,
      end: TWO_PI,
      width,
      color,
      depthTest: true,
    },
    {
      kind: "arc",
      center: botC,
      x: ax,
      y: az,
      start: 0,
      end: TWO_PI,
      width,
      color,
      depthTest: true,
    },
    {
      kind: "arc",
      center: topC,
      x: ax,
      y: ay,
      start: 0,
      end: Math.PI,
      width,
      color,
      depthTest: true,
    },
    {
      kind: "arc",
      center: botC,
      x: ax,
      y: scale3(b.uy, -r),
      start: 0,
      end: Math.PI,
      width,
      color,
      depthTest: true,
    },
    {
      kind: "polyline",
      points: [pt(b, r, -hh, 0), pt(b, r, hh, 0)],
      width,
      color,
      depthTest: true,
    },
    {
      kind: "polyline",
      points: [pt(b, -r, -hh, 0), pt(b, -r, hh, 0)],
      width,
      color,
      depthTest: true,
    },
    {
      kind: "polyline",
      points: [pt(b, 0, -hh, r), pt(b, 0, hh, r)],
      width,
      color,
      depthTest: true,
    },
    {
      kind: "polyline",
      points: [pt(b, 0, -hh, -r), pt(b, 0, hh, -r)],
      width,
      color,
      depthTest: true,
    },
  );
}

/**
 * Generates color-coded `render.debug_draw` wireframe shapes for all bounded Volumes,
 * adding a translucent outer `blendRadius` shell when a Volume Entity is selected.
 */
export function volumeGizmoShapes(
  volumes: readonly VolumeInfo[],
  selectedEntities: ReadonlySet<number>,
): VolumeDebugShape[] {
  const out: VolumeDebugShape[] = [];
  for (const vol of volumes) {
    if (vol.unbound) continue;
    const b = basisOf(vol.matrix);
    if (!b) continue;
    const selected = selectedEntities.has(vol.entity);
    const width = selected ? 2 : 1;
    emitWireShape(out, b, vol, 0, colorFor(vol, selected, 1), width);
    if (selected && vol.blendRadius > 1e-4) {
      emitWireShape(out, b, vol, vol.blendRadius, colorFor(vol, true, 0.45), 1);
    }
  }
  return out;
}
