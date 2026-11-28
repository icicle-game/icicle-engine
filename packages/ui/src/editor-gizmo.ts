import type { Optional } from "@icicle-engine/core";
import type { CameraView } from "@icicle-engine/render";
import type { LayoutRect } from "./layout.ts";
import { darkEditorTheme, type UiTheme } from "./theme.ts";
import type { UiColor, UiNode, UiVectorStroke } from "./ui-tree.ts";

export type GizmoMode = "translate" | "rotate" | "scale";
export type GizmoAxis = "x" | "y" | "z";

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
    visible: Math.abs(ndcX) <= 1.5 && Math.abs(ndcY) <= 1.5,
    viewDepth: -vz,
  };
}

export interface TransformGizmoUiOptions {
  readonly view: CameraView;
  readonly viewportRect: LayoutRect;
  readonly mode: GizmoMode;
  readonly worldPosition: readonly [number, number, number];
  readonly onAxisDelta: (axis: GizmoAxis, worldDelta: number) => void;
  /** Active UI scale factor (`physicalPx / logicalPx`); defaults to `1`. */
  readonly uiScale?: Optional<number>;
  readonly theme?: Optional<UiTheme>;
}

/**
 * Renders a studio-grade GPU-drawn 3D Transform Gizmo (smooth analytical SDF anti-aliased shafts,
 * directional arrowheads, pivot halo, and constant screen-space draggable X/Y/Z axis handles).
 */
export function buildTransformGizmoUi(options: TransformGizmoUiOptions): readonly UiNode[] {
  const theme = options.theme ?? darkEditorTheme;
  const origin = projectWorldPoint(options.view, options.worldPosition);
  if (!origin.visible) return [];

  const camDist = Math.max(0.8, Math.abs(origin.viewDepth));
  const axisWorldLen = Math.max(0.25, camDist * 0.15);
  const axes: readonly {
    readonly axis: GizmoAxis;
    readonly dir: readonly [number, number, number];
    readonly color: UiColor;
    readonly label: string;
  }[] = [
    { axis: "x", dir: [1, 0, 0], color: theme.axisX, label: "X" },
    { axis: "y", dir: [0, 1, 0], color: theme.axisY, label: "Y" },
    { axis: "z", dir: [0, 0, 1], color: theme.axisZ, label: "Z" },
  ];

  const s = Math.max(0.5, Math.min(2.5, options.uiScale ?? 1));
  const nodes: UiNode[] = [];
  const vectorStrokes: UiVectorStroke[] = [];
  const ox = origin.x / s - options.viewportRect.x;
  const oy = origin.y / s - options.viewportRect.y;

  // Rotation mode displays a crisp subtle outer ring around the pivot.
  if (options.mode === "rotate") {
    const ringPts: (readonly [number, number])[] = [];
    const r = 48;
    const segs = 28;
    for (let i = 0; i < segs; i++) {
      const a = (i / segs) * Math.PI * 2;
      ringPts.push([ox + Math.cos(a) * r, oy + Math.sin(a) * r]);
    }
    vectorStrokes.push({
      points: ringPts,
      width: 1.5,
      color: [0.95, 0.96, 1, 0.35],
      closed: true,
    });
  }

  for (const item of axes) {
    const tipWorld: readonly [number, number, number] = [
      options.worldPosition[0] + item.dir[0] * axisWorldLen,
      options.worldPosition[1] + item.dir[1] * axisWorldLen,
      options.worldPosition[2] + item.dir[2] * axisWorldLen,
    ];
    const tip = projectWorldPoint(options.view, tipWorld);
    if (!tip.visible) continue;

    const rawVx = (tip.x - origin.x) / s;
    const rawVy = (tip.y - origin.y) / s;
    const rawPixelLen = Math.hypot(rawVx, rawVy);
    if (rawPixelLen < 4) continue;
    const ux = rawVx / rawPixelLen;
    const uy = rawVy / rawPixelLen;
    // Constant ergonomic screen-space arm length (40..66px) with exact 1:1 world-per-pixel tracking.
    const visualLen = Math.min(66, Math.max(40, rawPixelLen));
    const tx = ox + ux * visualLen;
    const ty = oy + uy * visualLen;
    const worldPerPixel = axisWorldLen / rawPixelLen;

    // Dark outline shadow under the shaft for clean legibility against bright 3D highlights.
    vectorStrokes.push({
      points: [
        [ox, oy],
        [tx, ty],
      ],
      width: 4.5,
      color: [0.02, 0.03, 0.05, 0.55],
    });
    // Crisp colored axis shaft.
    vectorStrokes.push({
      points: [
        [ox, oy],
        [tx, ty],
      ],
      width: 2.4,
      color: item.color,
    });

    // Arrow chevron near tip in translate mode.
    if (options.mode === "translate") {
      const px = -uy;
      const py = ux;
      const baseX = tx - ux * 14;
      const baseY = ty - uy * 14;
      const tipX = tx - ux * 7;
      const tipY = ty - uy * 7;
      vectorStrokes.push({
        points: [
          [baseX + px * 5, baseY + py * 5],
          [tipX, tipY],
          [baseX - px * 5, baseY - py * 5],
        ],
        width: 2.2,
        color: item.color,
      });
    }

    // Draggable axis tip handle pill.
    const handleSize = options.mode === "scale" ? 18 : 20;
    nodes.push({
      id: `gizmo-axis-${item.axis}`,
      kind: "button",
      text: item.label,
      style: {
        position: "absolute",
        left: Math.round(tx - handleSize / 2),
        top: Math.round(ty - handleSize / 2),
        width: handleSize,
        height: handleSize,
        borderRadius: options.mode === "scale" ? 4 : handleSize / 2,
        backgroundColor: item.color,
        hoverBackgroundColor: [1, 1, 1, 1],
        borderColor: [0.04, 0.05, 0.08, 0.85],
        borderWidth: 1.5,
        shadowBlur: 6,
        shadowOffsetY: 2,
        shadowColor: [0, 0, 0, 0.5],
        color: [0.04, 0.05, 0.08, 1],
        fontSize: 10,
        fontWeight: "bold",
        textAlign: "center",
        cursor: "grab",
        zIndex: 65,
      },
      onDrag: (ev) => {
        const projectedPx = ev.dx * ux + ev.dy * uy;
        const worldDelta = projectedPx * worldPerPixel;
        options.onAxisDelta(item.axis, worldDelta);
      },
    });
  }

  // Single non-interactive overlay layer holding all anti-aliased vector axis shafts.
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
  };

  // Center pivot ring handle.
  const pivotNode: UiNode = {
    id: "gizmo-pivot",
    kind: "box",
    style: {
      position: "absolute",
      left: Math.round(ox - 6),
      top: Math.round(oy - 6),
      width: 12,
      height: 12,
      borderRadius: 6,
      backgroundColor: [0.96, 0.97, 1, 0.95],
      borderColor: [0.06, 0.08, 0.12, 0.9],
      borderWidth: 2,
      shadowBlur: 6,
      shadowColor: [0, 0, 0, 0.45],
      zIndex: 60,
    },
  };

  return [vectorLayer, pivotNode, ...nodes];
}
