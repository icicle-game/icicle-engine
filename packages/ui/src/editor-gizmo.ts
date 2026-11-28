import type { Optional } from "@icicle-engine/core";
import type { CameraView } from "@icicle-engine/render";
import type { LayoutRect } from "./layout.ts";
import { darkEditorTheme, type UiTheme } from "./theme.ts";
import type { UiColor, UiNode } from "./ui-tree.ts";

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
  readonly theme?: Optional<UiTheme>;
}

/**
 * Renders an interactive GPU-drawn 3D Transform Gizmo (X/Y/Z axis stems & draggable handles)
 * over the active 3D Viewport, projecting pointer drag deltas cleanly onto each world axis.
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

  const nodes: UiNode[] = [];
  const ox = origin.x - options.viewportRect.x;
  const oy = origin.y - options.viewportRect.y;

  // Center pivot handle.
  nodes.push({
    id: "gizmo-pivot",
    kind: "box",
    style: {
      position: "absolute",
      left: Math.round(ox - 5),
      top: Math.round(oy - 5),
      width: 10,
      height: 10,
      borderRadius: 5,
      backgroundColor: [1, 1, 1, 0.92],
      borderColor: theme.bgCanvas,
      borderWidth: 1,
      zIndex: 60,
    },
  });

  for (const item of axes) {
    const tipWorld: readonly [number, number, number] = [
      options.worldPosition[0] + item.dir[0] * axisWorldLen,
      options.worldPosition[1] + item.dir[1] * axisWorldLen,
      options.worldPosition[2] + item.dir[2] * axisWorldLen,
    ];
    const tip = projectWorldPoint(options.view, tipWorld);
    if (!tip.visible) continue;

    const rawVx = tip.x - origin.x;
    const rawVy = tip.y - origin.y;
    const rawPixelLen = Math.hypot(rawVx, rawVy);
    if (rawPixelLen < 4) continue;
    const ux = rawVx / rawPixelLen;
    const uy = rawVy / rawPixelLen;
    // Constant ergonomic screen-space arm length (36..64px), while preserving exact 1:1 world-per-pixel tracking.
    const visualLen = Math.min(64, Math.max(36, rawPixelLen));
    const vx = ux * visualLen;
    const vy = uy * visualLen;
    const tx = ox + vx;
    const ty = oy + vy;
    const worldPerPixel = axisWorldLen / rawPixelLen;

    // Draw axis stem using discrete anti-aliased dots/segments along the projected ray.
    const steps = Math.max(4, Math.min(10, Math.floor(visualLen / 7)));
    for (let s = 1; s < steps; s++) {
      const t = s / steps;
      nodes.push({
        id: `gizmo-stem-${item.axis}-${s}`,
        kind: "box",
        style: {
          position: "absolute",
          left: Math.round(ox + vx * t - 2),
          top: Math.round(oy + vy * t - 2),
          width: 4,
          height: 4,
          borderRadius: 2,
          backgroundColor: item.color,
          zIndex: 55,
        },
      });
    }

    // Draggable axis tip handle.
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
        borderRadius: options.mode === "scale" ? 3 : handleSize / 2,
        padding: [2, 5],
        backgroundColor: item.color,
        hoverBackgroundColor: [1, 1, 1, 1],
        color: [0.05, 0.06, 0.08, 1],
        fontSize: 11,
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

  return nodes;
}
