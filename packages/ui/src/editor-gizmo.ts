import type { Nullable, Optional } from "@icicle-engine/core";
import type { CameraView } from "@icicle-engine/render";
import type { LayoutRect } from "./layout.ts";
import { darkEditorTheme, type UiTheme } from "./theme.ts";
import type { UiColor, UiDragEvent, UiNode, UiVectorStroke, UiVectorTriangle } from "./ui-tree.ts";

export type GizmoMode = "translate" | "rotate" | "scale";
export type GizmoAxis = "x" | "y" | "z";
export type GizmoPlane = "xy" | "xz" | "yz";

export interface ProjectedPoint {
  readonly x: number;
  readonly y: number;
  readonly visible: boolean;
  readonly viewDepth: number;
}

/** Projects a 3D world-space point into target-space screen pixels for `view`. */
export function projectWorldPoint(
  view: CameraView,
  point: readonly [number, number, number],
): ProjectedPoint {
  // view.transform is row-major 3x4 camera world matrix [R | t]; view-from-world is R^T * (p - t).
  const m = view.transform;
  const dx = point[0] - (m[3] ?? 0);
  const dy = point[1] - (m[7] ?? 0);
  const dz = point[2] - (m[11] ?? 0);
  const vx = (m[0] ?? 1) * dx + (m[4] ?? 0) * dy + (m[8] ?? 0) * dz;
  const vy = (m[1] ?? 0) * dx + (m[5] ?? 1) * dy + (m[9] ?? 0) * dz;
  const vz = (m[2] ?? 0) * dx + (m[6] ?? 0) * dy + (m[10] ?? 1) * dz;

  // Column-major 4x4 projection matrix.
  const p = view.projection;
  const cx = (p[0] ?? 1) * vx + (p[4] ?? 0) * vy + (p[8] ?? 0) * vz + (p[12] ?? 0);
  const cy = (p[1] ?? 0) * vx + (p[5] ?? 1) * vy + (p[9] ?? 0) * vz + (p[13] ?? 0);
  const cw = (p[3] ?? 0) * vx + (p[7] ?? 0) * vy + (p[11] ?? 0) * vz + (p[15] ?? 1);
  if (cw <= 1e-5) {
    return { x: 0, y: 0, visible: false, viewDepth: -vz };
  }
  const ndcX = cx / cw;
  const ndcY = cy / cw;
  const [vpX, vpY, vpW, vpH] = view.viewport;
  return {
    x: vpX + (ndcX * 0.5 + 0.5) * vpW,
    y: vpY + (0.5 - ndcY * 0.5) * vpH,
    visible: Math.abs(ndcX) <= 1.8 && Math.abs(ndcY) <= 1.8,
    viewDepth: -vz,
  };
}

export interface TransformGizmoUiOptions {
  readonly view: CameraView;
  readonly viewportRect: LayoutRect;
  readonly mode: GizmoMode;
  readonly worldPosition: readonly [number, number, number];
  readonly onAxisDelta: (axis: GizmoAxis, worldDelta: number) => void;
  /** Invoked when dragging a planar move handle (`xy`, `xz`, `yz`) with world deltas along each plane axis. */
  readonly onPlaneDelta?: Optional<(plane: GizmoPlane, deltaA: number, deltaB: number) => void>;
  /** Invoked when dragging the center uniform-scale cube in `scale` mode. */
  readonly onUniformScale?: Optional<(worldDelta: number) => void>;
  /** Currently hovered or captured gizmo handle id for studio gold active highlighting. */
  readonly activeHandleId?: Optional<Nullable<string>>;
  /** Active UI scale factor (`physicalPx / logicalPx`); defaults to `1`. */
  readonly uiScale?: Optional<number>;
  readonly theme?: Optional<UiTheme>;
}

interface AxisPalette {
  readonly base: UiColor;
  readonly lit: UiColor;
  readonly shade: UiColor;
}

const GOLD_PALETTE: AxisPalette = {
  base: [1.0, 0.84, 0.25, 1],
  lit: [1.0, 0.94, 0.58, 1],
  shade: [0.78, 0.6, 0.12, 1],
};

const NEUTRAL_CUBE_PALETTE: AxisPalette = {
  base: [0.84, 0.86, 0.9, 1],
  lit: [0.97, 0.98, 1.0, 1],
  shade: [0.56, 0.59, 0.65, 1],
};

function withAlpha(c: UiColor, alpha: number): UiColor {
  return [c[0], c[1], c[2], Math.max(0, Math.min(1, c[3] * alpha))];
}

function shadeColor(c: UiColor, factor: number): UiColor {
  return [
    Math.min(1, Math.max(0, c[0] * factor)),
    Math.min(1, Math.max(0, c[1] * factor)),
    Math.min(1, Math.max(0, c[2] * factor)),
    c[3],
  ];
}

function paletteFor(base: UiColor, active: boolean): AxisPalette {
  if (active) return GOLD_PALETTE;
  return {
    base,
    lit: [
      Math.min(1, base[0] * 1.18 + 0.12),
      Math.min(1, base[1] * 1.18 + 0.12),
      Math.min(1, base[2] * 1.18 + 0.12),
      base[3],
    ],
    shade: shadeColor(base, 0.64),
  };
}

function dot3(a: readonly [number, number, number], b: readonly [number, number, number]): number {
  return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
}

function normalize3(v: readonly [number, number, number]): [number, number, number] {
  const len = Math.hypot(v[0], v[1], v[2]) || 1;
  return [v[0] / len, v[1] / len, v[2] / len];
}

interface AxisSpec {
  readonly axis: GizmoAxis;
  readonly dir: readonly [number, number, number];
  readonly u: readonly [number, number, number];
  readonly v: readonly [number, number, number];
  readonly color: UiColor;
  readonly labelZh: string;
}

const CUBE_FACES: readonly {
  readonly normal: readonly [number, number, number];
  readonly corners: readonly [number, number, number, number];
  readonly shade: "lit" | "base" | "shade";
}[] = [
  { normal: [1, 0, 0], corners: [1, 3, 7, 5], shade: "base" },
  { normal: [-1, 0, 0], corners: [4, 6, 2, 0], shade: "shade" },
  { normal: [0, 1, 0], corners: [2, 6, 7, 3], shade: "lit" },
  { normal: [0, -1, 0], corners: [0, 1, 5, 4], shade: "shade" },
  { normal: [0, 0, 1], corners: [4, 5, 7, 6], shade: "base" },
  { normal: [0, 0, -1], corners: [1, 0, 2, 3], shade: "shade" },
];

/**
 * Renders a studio-grade Unity 6 / Blender-style 3D Transform Gizmo using GPU analytical SDF
 * strokes and filled triangles:
 * - Move: depth-sorted crisp shafts, 2-tone 3D-shaded solid cones, translucent XY/XZ/YZ plane handles
 * - Rotate: true 3D perspective-projected orthogonal RGB rings with front/back hemisphere depth cueing
 * - Scale: crisp shafts, 3D-shaded solid tip cubes, and a center uniform-scale 3D cube
 */
export function buildTransformGizmoUi(options: TransformGizmoUiOptions): readonly UiNode[] {
  const theme = options.theme ?? darkEditorTheme;
  const origin = projectWorldPoint(options.view, options.worldPosition);
  if (!origin.visible) return [];

  const s = Math.max(0.5, Math.min(2.5, options.uiScale ?? 1));
  const vpLogicalH = Math.max(120, options.view.viewport[3] / s);
  const projScaleY = Math.max(0.1, Math.abs(options.view.projection[5] ?? 1));
  const isPerspective = options.view.projection[11] === -1;
  const camDist = Math.max(0.35, Math.abs(origin.viewDepth));
  const targetScreenRadius = 82;
  const worldRadius = Math.max(
    0.12,
    isPerspective
      ? (targetScreenRadius / (vpLogicalH * 0.5)) * (camDist / projScaleY)
      : targetScreenRadius / (vpLogicalH * 0.5) / projScaleY,
  );

  const camPos: readonly [number, number, number] = [
    options.view.transform[3] ?? 0,
    options.view.transform[7] ?? 0,
    options.view.transform[11] ?? 0,
  ];
  const toCam = isPerspective
    ? normalize3([
        camPos[0] - options.worldPosition[0],
        camPos[1] - options.worldPosition[1],
        camPos[2] - options.worldPosition[2],
      ])
    : normalize3([
        options.view.transform[2] ?? 0,
        options.view.transform[6] ?? 0,
        options.view.transform[10] ?? 1,
      ]);

  const toLocal = (pt: ProjectedPoint): readonly [number, number] => [
    pt.x / s - options.viewportRect.x,
    pt.y / s - options.viewportRect.y,
  ];
  const [ox, oy] = toLocal(origin);

  const axisSpecs: readonly AxisSpec[] = [
    {
      axis: "x",
      dir: [1, 0, 0],
      u: [0, 1, 0],
      v: [0, 0, 1],
      color: theme.axisX,
      labelZh: "X 轴",
    },
    {
      axis: "y",
      dir: [0, 1, 0],
      u: [0, 0, 1],
      v: [1, 0, 0],
      color: theme.axisY,
      labelZh: "Y 轴",
    },
    {
      axis: "z",
      dir: [0, 0, 1],
      u: [1, 0, 0],
      v: [0, 1, 0],
      color: theme.axisZ,
      labelZh: "Z 轴",
    },
  ];

  const activeId = options.activeHandleId ?? null;
  const isHandleActive = (baseId: string): boolean =>
    activeId === baseId || Boolean(activeId?.startsWith(`${baseId}-`));
  const planeTriangles: UiVectorTriangle[] = [];
  const planeStrokes: UiVectorStroke[] = [];
  const vectorStrokes: UiVectorStroke[] = [];
  const vectorTriangles: UiVectorTriangle[] = [];
  const handleNodes: UiNode[] = [];

  const pushProjectedCube = (
    center: readonly [number, number, number],
    half: number,
    palette: AxisPalette,
    fade: number,
  ): void => {
    const corners: (readonly [number, number])[] = [];
    for (let i = 0; i < 8; i++) {
      const sx = i & 1 ? half : -half;
      const sy = i & 2 ? half : -half;
      const sz = i & 4 ? half : -half;
      const pt = projectWorldPoint(options.view, [center[0] + sx, center[1] + sy, center[2] + sz]);
      if (!pt.visible) return;
      corners.push(toLocal(pt));
    }
    const visibleFaces = CUBE_FACES.map((f) => {
      const faceToCam = isPerspective
        ? normalize3([
            camPos[0] - (center[0] + f.normal[0] * half),
            camPos[1] - (center[1] + f.normal[1] * half),
            camPos[2] - (center[2] + f.normal[2] * half),
          ])
        : toCam;
      return { face: f, depth: dot3(f.normal, faceToCam) };
    })
      .filter((entry) => entry.depth > 0.02)
      .sort((a, b) => a.depth - b.depth);
    for (const { face } of visibleFaces) {
      const p0 = corners[face.corners[0]] as readonly [number, number];
      const p1 = corners[face.corners[1]] as readonly [number, number];
      const p2 = corners[face.corners[2]] as readonly [number, number];
      const p3 = corners[face.corners[3]] as readonly [number, number];
      const faceColor = withAlpha(palette[face.shade], fade);
      vectorTriangles.push(
        { points: [p0, p1, p2], color: faceColor },
        { points: [p0, p2, p3], color: faceColor },
      );
    }
  };

  if (options.mode === "rotate") {
    const backStrokes: UiVectorStroke[] = [];
    const frontStrokes: UiVectorStroke[] = [];
    const placedHandles: (readonly [number, number])[] = [];
    const segs = 48;

    for (const item of axisSpecs) {
      const handleId = `gizmo-axis-${item.axis}`;
      const isActive = isHandleActive(handleId);
      const palette = paletteFor(item.color, isActive);

      const ringPts: {
        readonly local: readonly [number, number];
        readonly world: readonly [number, number, number];
        readonly visible: boolean;
        readonly facing: number;
      }[] = [];

      for (let i = 0; i < segs; i++) {
        const theta = (i / segs) * Math.PI * 2;
        const ct = Math.cos(theta);
        const st = Math.sin(theta);
        const wx = options.worldPosition[0] + (item.u[0] * ct + item.v[0] * st) * worldRadius;
        const wy = options.worldPosition[1] + (item.u[1] * ct + item.v[1] * st) * worldRadius;
        const wz = options.worldPosition[2] + (item.u[2] * ct + item.v[2] * st) * worldRadius;
        const pr = projectWorldPoint(options.view, [wx, wy, wz]);
        const radial = normalize3([
          wx - options.worldPosition[0],
          wy - options.worldPosition[1],
          wz - options.worldPosition[2],
        ]);
        ringPts.push({
          local: toLocal(pr),
          world: [wx, wy, wz],
          visible: pr.visible,
          facing: dot3(radial, toCam),
        });
      }

      let bestIdx = -1;
      let bestScore = -Infinity;
      for (let i = 0; i < segs; i++) {
        const a = ringPts[i] as (typeof ringPts)[number];
        const b = ringPts[(i + 1) % segs] as (typeof ringPts)[number];
        if (!a.visible || !b.visible) continue;
        const midFacing = (a.facing + b.facing) * 0.5;
        if (midFacing < -0.04) {
          backStrokes.push({
            points: [a.local, b.local],
            width: isActive ? 1.8 : 1.3,
            color: withAlpha(palette.base, isActive ? 0.42 : 0.18),
          });
        } else {
          frontStrokes.push({
            points: [a.local, b.local],
            width: isActive ? 5.2 : 4.2,
            color: [0.02, 0.03, 0.05, 0.36],
          });
          frontStrokes.push({
            points: [a.local, b.local],
            width: isActive ? 3.4 : 2.5,
            color: withAlpha(palette.base, 0.96),
          });
        }

        // Choose an ergonomic, well-separated front-hemisphere grab point on this ring.
        const distFromPivot = Math.hypot(a.local[0] - ox, a.local[1] - oy);
        if (a.facing > -0.15 && distFromPivot > 24) {
          let minSep = 60;
          for (const prev of placedHandles) {
            minSep = Math.min(minSep, Math.hypot(a.local[0] - prev[0], a.local[1] - prev[1]));
          }
          const score = a.facing * 2.2 + Math.min(minSep, 48) * 0.045 + distFromPivot * 0.01;
          if (score > bestScore) {
            bestScore = score;
            bestIdx = i;
          }
        }
      }

      if (bestIdx >= 0) {
        // Place primary grab handle at bestIdx plus spaced secondary handles along the front arc
        // so dragging anywhere on the visible ring arc works effortlessly.
        const arcIndices: number[] = [bestIdx];
        for (const offset of [-10, -5, 5, 10]) {
          const cand = (bestIdx + offset + segs) % segs;
          const pt = ringPts[cand] as (typeof ringPts)[number];
          if (!pt.visible || pt.facing < 0.02) continue;
          const farEnough = arcIndices.every((idx) => {
            const other = ringPts[idx] as (typeof ringPts)[number];
            return Math.hypot(pt.local[0] - other.local[0], pt.local[1] - other.local[1]) >= 22;
          });
          if (farEnough) arcIndices.push(cand);
        }

        placedHandles.push((ringPts[bestIdx] as (typeof ringPts)[number]).local);
        arcIndices.forEach((ptIdx, k) => {
          const cur = ringPts[ptIdx] as (typeof ringPts)[number];
          const prev = ringPts[(ptIdx - 1 + segs) % segs] as (typeof ringPts)[number];
          const next = ringPts[(ptIdx + 1) % segs] as (typeof ringPts)[number];
          const tanA = prev.visible ? prev.local : cur.local;
          const tanB = next.visible ? next.local : cur.local;
          const tanX = tanB[0] - tanA[0];
          const tanY = tanB[1] - tanA[1];
          const tanLen = Math.hypot(tanX, tanY) || 1;
          const tux = tanX / tanLen;
          const tuy = tanY / tanLen;
          const grabSize = 24;
          handleNodes.push({
            id: k === 0 ? handleId : `${handleId}-arc${k}`,
            kind: "button",
            primaryButtonOnly: true,
            tooltip: {
              title: `绕 ${item.labelZh} 旋转`,
              description: "按住沿圆环切线方向拖动旋转选中实体。",
            },
            style: {
              position: "absolute",
              left: Math.round(cur.local[0] - grabSize / 2),
              top: Math.round(cur.local[1] - grabSize / 2),
              width: grabSize,
              height: grabSize,
              borderRadius: grabSize / 2,
              backgroundColor: [0, 0, 0, 0],
              cursor: "grab",
              zIndex: 66,
            },
            onDrag: (ev) => {
              if (ev.button !== 0) return;
              const tangentPx = ev.dx * tux + ev.dy * tuy;
              const radians = tangentPx / Math.max(36, targetScreenRadius);
              options.onAxisDelta(item.axis, radians);
            },
          });
        });
      }
    }

    // Subtle outer screen-space gimbal silhouette ring around the virtual trackball.
    const outerPts: (readonly [number, number])[] = [];
    const outerR = targetScreenRadius + 3;
    for (let i = 0; i < 48; i++) {
      const a = (i / 48) * Math.PI * 2;
      outerPts.push([ox + Math.cos(a) * outerR, oy + Math.sin(a) * outerR]);
    }
    vectorStrokes.push(
      ...backStrokes,
      { points: outerPts, width: 1.2, color: [0.95, 0.96, 1, 0.25], closed: true },
      ...frontStrokes,
    );

    // Soft translucent virtual trackball disk behind the rings.
    const discR = Math.round(targetScreenRadius);
    const trackballBackdrop: UiNode = {
      id: "gizmo-rotate-disc",
      kind: "box",
      style: {
        position: "absolute",
        left: Math.round(ox - discR),
        top: Math.round(oy - discR),
        width: discR * 2,
        height: discR * 2,
        borderRadius: discR,
        backgroundColor: [0.05, 0.06, 0.09, 0.11],
        zIndex: 52,
      },
    };
    const vectorLayer: UiNode = {
      id: "gizmo-vectors",
      kind: "box",
      style: {
        position: "absolute",
        left: 0,
        top: 0,
        width: options.viewportRect.width,
        height: options.viewportRect.height,
        zIndex: 55,
      },
      vectorPaths: vectorStrokes,
      vectorTriangles,
    };
    return [trackballBackdrop, vectorLayer, ...handleNodes];
  }

  // Project all 3 world axes for Move / Scale modes and depth-sort back-to-front.
  const projectedAxes = axisSpecs
    .map((spec) => {
      const tipWorld: readonly [number, number, number] = [
        options.worldPosition[0] + spec.dir[0] * worldRadius,
        options.worldPosition[1] + spec.dir[1] * worldRadius,
        options.worldPosition[2] + spec.dir[2] * worldRadius,
      ];
      const tip = projectWorldPoint(options.view, tipWorld);
      const localTip = toLocal(tip);
      const vx = localTip[0] - ox;
      const vy = localTip[1] - oy;
      const pixelLen = Math.hypot(vx, vy);
      const dotCam = Math.abs(dot3(spec.dir, toCam));
      const fade = dotCam > 0.88 ? Math.max(0.22, 1 - (dotCam - 0.88) / 0.09) : 1;
      return {
        spec,
        tipWorld,
        tip,
        localTip,
        vx,
        vy,
        pixelLen,
        dotCam,
        fade,
      };
    })
    .filter((a) => a.tip.visible && a.pixelLen >= 6 && a.dotCam < 0.965);

  const axisByKey = new Map(projectedAxes.map((a) => [a.spec.axis, a]));

  // Move mode planar handles (XY / XZ / YZ translucent squares).
  if (options.mode === "translate") {
    const planes: readonly {
      readonly id: GizmoPlane;
      readonly a: GizmoAxis;
      readonly b: GizmoAxis;
      readonly normal: readonly [number, number, number];
      readonly color: UiColor;
      readonly labelZh: string;
    }[] = [
      { id: "xy", a: "x", b: "y", normal: [0, 0, 1], color: theme.axisZ, labelZh: "XY 平面" },
      { id: "xz", a: "x", b: "z", normal: [0, 1, 0], color: theme.axisY, labelZh: "XZ 平面" },
      { id: "yz", a: "y", b: "z", normal: [1, 0, 0], color: theme.axisX, labelZh: "YZ 平面" },
    ];
    const lo = 0.24;
    const hi = 0.48;
    for (const plane of planes) {
      if (Math.abs(dot3(plane.normal, toCam)) < 0.2) continue;
      const axA = axisByKey.get(plane.a);
      const axB = axisByKey.get(plane.b);
      if (!axA || !axB) continue;
      const det = axA.vx * axB.vy - axA.vy * axB.vx;
      if (Math.abs(det) < 16) continue;

      const corner = (fa: number, fb: number): Optional<readonly [number, number]> => {
        const pt = projectWorldPoint(options.view, [
          options.worldPosition[0] + (axA.spec.dir[0] * fa + axB.spec.dir[0] * fb) * worldRadius,
          options.worldPosition[1] + (axA.spec.dir[1] * fa + axB.spec.dir[1] * fb) * worldRadius,
          options.worldPosition[2] + (axA.spec.dir[2] * fa + axB.spec.dir[2] * fb) * worldRadius,
        ]);
        return pt.visible ? toLocal(pt) : undefined;
      };
      const p00 = corner(lo, lo);
      const p10 = corner(hi, lo);
      const p11 = corner(hi, hi);
      const p01 = corner(lo, hi);
      if (!p00 || !p10 || !p11 || !p01) continue;

      const planeHandleId = `gizmo-plane-${plane.id}`;
      const isActive = activeId === planeHandleId;
      const col = isActive ? GOLD_PALETTE.base : plane.color;
      planeTriangles.push(
        { points: [p00, p10, p11], color: withAlpha(col, isActive ? 0.5 : 0.24) },
        { points: [p00, p11, p01], color: withAlpha(col, isActive ? 0.5 : 0.24) },
      );
      planeStrokes.push({
        points: [p00, p10, p11, p01],
        width: isActive ? 1.8 : 1.3,
        color: withAlpha(col, isActive ? 0.98 : 0.78),
        closed: true,
      });

      const cx = (p00[0] + p10[0] + p11[0] + p01[0]) * 0.25;
      const cy = (p00[1] + p10[1] + p11[1] + p01[1]) * 0.25;
      const grab = 18;
      handleNodes.push({
        id: planeHandleId,
        kind: "button",
        primaryButtonOnly: true,
        tooltip: {
          title: `在 ${plane.labelZh} 移动`,
          description: "按住拖动沿双轴平面自由平移选中实体。",
        },
        style: {
          position: "absolute",
          left: Math.round(cx - grab / 2),
          top: Math.round(cy - grab / 2),
          width: grab,
          height: grab,
          backgroundColor: [0, 0, 0, 0],
          cursor: "move",
          zIndex: 63,
        },
        onDrag: (ev) => {
          if (ev.button !== 0) return;
          const da = ((ev.dx * axB.vy - ev.dy * axB.vx) / det) * worldRadius;
          const db = ((axA.vx * ev.dy - axA.vy * ev.dx) / det) * worldRadius;
          if (options.onPlaneDelta) {
            options.onPlaneDelta(plane.id, da, db);
          } else {
            options.onAxisDelta(plane.a, da);
            options.onAxisDelta(plane.b, db);
          }
        },
      });
    }
  }

  // Sort axes back-to-front so nearer axes render cleanly over farther ones.
  const sortedAxes = [...projectedAxes].sort((a, b) => b.tip.viewDepth - a.tip.viewDepth);
  for (const item of sortedAxes) {
    const handleId = `gizmo-axis-${item.spec.axis}`;
    const isActive = isHandleActive(handleId);
    const palette = paletteFor(item.spec.color, isActive);
    const ux = item.vx / item.pixelLen;
    const uy = item.vy / item.pixelLen;
    const worldPerPixel = worldRadius / item.pixelLen;
    const startOff = options.mode === "scale" ? 10 : 7;
    const endInset = options.mode === "translate" ? Math.min(15, item.pixelLen * 0.35) : 5;
    const sx = ox + ux * Math.min(startOff, item.pixelLen * 0.25);
    const sy = oy + uy * Math.min(startOff, item.pixelLen * 0.25);
    const ex = item.localTip[0] - ux * endInset;
    const ey = item.localTip[1] - uy * endInset;

    if (Math.hypot(ex - sx, ey - sy) > 2) {
      vectorStrokes.push({
        points: [
          [sx, sy],
          [ex, ey],
        ],
        width: isActive ? 5.0 : 4.0,
        color: [0.02, 0.03, 0.05, 0.38 * item.fade],
      });
      vectorStrokes.push({
        points: [
          [sx, sy],
          [ex, ey],
        ],
        width: isActive ? 3.2 : 2.5,
        color: withAlpha(palette.base, item.fade),
      });
    }

    if (options.mode === "translate") {
      // Solid 2-tone 3D-shaded conical arrowhead.
      const coneLen = Math.min(19, Math.max(11, item.pixelLen * 0.28));
      const coneHalfW = isActive ? 6.6 : 5.7;
      const tipX = item.localTip[0];
      const tipY = item.localTip[1];
      const baseX = tipX - ux * coneLen;
      const baseY = tipY - uy * coneLen;
      const px = -uy * coneHalfW;
      const py = ux * coneHalfW;
      vectorTriangles.push(
        {
          points: [
            [tipX, tipY],
            [baseX + px, baseY + py],
            [baseX, baseY],
          ],
          color: withAlpha(palette.lit, item.fade),
        },
        {
          points: [
            [tipX, tipY],
            [baseX, baseY],
            [baseX - px, baseY - py],
          ],
          color: withAlpha(palette.shade, item.fade),
        },
      );
    } else {
      // Solid 3D-projected 3-face shaded cube at the tip of the Scale axis.
      pushProjectedCube(item.tipWorld, worldRadius * (isActive ? 0.11 : 0.095), palette, item.fade);
    }

    // Ergonomic transparent grab targets covering the axis tip AND mid-shaft (no text pill!).
    const tipGrab = 26;
    const gx = ox + ux * Math.max(16, item.pixelLen - 10);
    const gy = oy + uy * Math.max(16, item.pixelLen - 10);
    const axisTooltip = {
      title:
        options.mode === "scale" ? `沿 ${item.spec.labelZh} 缩放` : `沿 ${item.spec.labelZh} 移动`,
      description:
        options.mode === "scale"
          ? "按住沿该轴方向拖动缩放选中实体。"
          : "按住沿该轴方向拖动平移选中实体。",
    };
    const axisDrag = (ev: UiDragEvent) => {
      if (ev.button !== 0) return;
      const projectedPx = ev.dx * ux + ev.dy * uy;
      options.onAxisDelta(item.spec.axis, projectedPx * worldPerPixel);
    };
    handleNodes.push({
      id: handleId,
      kind: "button",
      primaryButtonOnly: true,
      tooltip: axisTooltip,
      style: {
        position: "absolute",
        left: Math.round(gx - tipGrab / 2),
        top: Math.round(gy - tipGrab / 2),
        width: tipGrab,
        height: tipGrab,
        borderRadius: tipGrab / 2,
        backgroundColor: [0, 0, 0, 0],
        cursor: "grab",
        zIndex: 66,
      },
      onDrag: axisDrag,
    });
    if (item.pixelLen >= 46) {
      const midGrab = 16;
      const mx = ox + ux * (item.pixelLen * 0.56);
      const my = oy + uy * (item.pixelLen * 0.56);
      handleNodes.push({
        id: `${handleId}-shaft`,
        kind: "button",
        primaryButtonOnly: true,
        tooltip: axisTooltip,
        style: {
          position: "absolute",
          left: Math.round(mx - midGrab / 2),
          top: Math.round(my - midGrab / 2),
          width: midGrab,
          height: midGrab,
          borderRadius: midGrab / 2,
          backgroundColor: [0, 0, 0, 0],
          cursor: "grab",
          zIndex: 65,
        },
        onDrag: axisDrag,
      });
    }
  }

  // Scale mode center uniform-scale 3D cube; Move mode clean subtle white pivot ring.
  let centerNode: Optional<UiNode>;
  if (options.mode === "scale") {
    const uniformActive = activeId === "gizmo-axis-uniform";
    pushProjectedCube(
      options.worldPosition,
      worldRadius * (uniformActive ? 0.125 : 0.11),
      uniformActive ? GOLD_PALETTE : NEUTRAL_CUBE_PALETTE,
      1,
    );
    const uGrab = 22;
    handleNodes.push({
      id: "gizmo-axis-uniform",
      kind: "button",
      primaryButtonOnly: true,
      tooltip: {
        title: "等比缩放 (XYZ)",
        description: "按住左右拖动同步等比缩放选中实体的全部三个轴。",
      },
      style: {
        position: "absolute",
        left: Math.round(ox - uGrab / 2),
        top: Math.round(oy - uGrab / 2),
        width: uGrab,
        height: uGrab,
        backgroundColor: [0, 0, 0, 0],
        cursor: "ew-resize",
        zIndex: 68,
      },
      onDrag: (ev) => {
        if (ev.button !== 0) return;
        const delta = (ev.dx - ev.dy) * 0.012;
        if (options.onUniformScale) {
          options.onUniformScale(delta);
        } else {
          options.onAxisDelta("x", delta);
          options.onAxisDelta("y", delta);
          options.onAxisDelta("z", delta);
        }
      },
    });
  } else {
    centerNode = {
      id: "gizmo-pivot",
      kind: "box",
      style: {
        position: "absolute",
        left: Math.round(ox - 4),
        top: Math.round(oy - 4),
        width: 8,
        height: 8,
        borderRadius: 4,
        backgroundColor: [1, 1, 1, 0.18],
        borderColor: [0.96, 0.97, 1, 0.92],
        borderWidth: 1.6,
        zIndex: 60,
      },
    };
  }

  const layers: UiNode[] = [];
  if (planeTriangles.length > 0 || planeStrokes.length > 0) {
    layers.push(
      {
        id: "gizmo-planes-fill",
        kind: "box",
        style: {
          position: "absolute",
          left: 0,
          top: 0,
          width: options.viewportRect.width,
          height: options.viewportRect.height,
          zIndex: 53,
        },
        vectorTriangles: planeTriangles,
      },
      {
        id: "gizmo-planes-border",
        kind: "box",
        style: {
          position: "absolute",
          left: 0,
          top: 0,
          width: options.viewportRect.width,
          height: options.viewportRect.height,
          zIndex: 54,
        },
        vectorPaths: planeStrokes,
      },
    );
  }
  layers.push({
    id: "gizmo-vectors",
    kind: "box",
    style: {
      position: "absolute",
      left: 0,
      top: 0,
      width: options.viewportRect.width,
      height: options.viewportRect.height,
      zIndex: 55,
    },
    vectorPaths: vectorStrokes,
    vectorTriangles,
  });
  if (centerNode) layers.push(centerNode);

  return [...layers, ...handleNodes];
}
