import type { Nullable } from "@icicle-engine/core";
import type { LayoutRect } from "./layout.ts";
import { withAlpha } from "./tokens/color.ts";
import type { DesignTokens } from "./tokens/tokens.ts";
import type { UiColor, UiNode, UiTooltip, UiVectorStroke } from "./ui-tree.ts";
import { buildDragNumber } from "./widgets.ts";

export interface VfxGraphNode {
  readonly id: string;
  readonly title: string;
  readonly stage: "spawn" | "shape" | "forces" | "collision" | "render";
  x: number;
  y: number;
  readonly params: Record<string, number>;
}

export interface VfxGraphEdge {
  readonly from: string;
  readonly to: string;
}

export interface VfxGraphState {
  selectedNodeId: Nullable<string>;
  nodes: VfxGraphNode[];
  edges: VfxGraphEdge[];
}

export function createDefaultVfxGraph(): VfxGraphState {
  return {
    selectedNodeId: "vfx-spawn",
    nodes: [
      {
        id: "vfx-spawn",
        title: "Spawn",
        stage: "spawn",
        x: 16,
        y: 18,
        params: { rate: 120, burst: 48 },
      },
      {
        id: "vfx-shape",
        title: "Shape",
        stage: "shape",
        x: 184,
        y: 18,
        params: { radius: 0.35, angle: 0.45 },
      },
      {
        id: "vfx-forces",
        title: "Forces",
        stage: "forces",
        x: 352,
        y: 18,
        params: { gravityY: -9.8, turbulence: 2.2 },
      },
      {
        id: "vfx-collision",
        title: "Collision",
        stage: "collision",
        x: 520,
        y: 18,
        params: { bounce: 0.62, friction: 0.18 },
      },
      {
        id: "vfx-render",
        title: "Output",
        stage: "render",
        x: 688,
        y: 18,
        params: { softFade: 0.25, stretch: 0.09 },
      },
    ],
    edges: [
      { from: "vfx-spawn", to: "vfx-shape" },
      { from: "vfx-shape", to: "vfx-forces" },
      { from: "vfx-forces", to: "vfx-collision" },
      { from: "vfx-collision", to: "vfx-render" },
    ],
  };
}

function stageAccent(stage: VfxGraphNode["stage"], t: DesignTokens): UiColor {
  switch (stage) {
    case "spawn":
      return t.color.status.success;
    case "shape":
      return t.color.accent.base;
    case "forces":
      return t.color.status.warning;
    case "collision":
      return t.color.status.danger;
    case "render":
      return t.color.assetType.scene;
  }
}

function stageTooltip(stage: VfxGraphNode["stage"]): UiTooltip {
  switch (stage) {
    case "spawn":
      return { title: "发射源 (Spawn)", description: "控制每秒持续发射速率与瞬时爆发粒子数。" };
    case "shape":
      return { title: "发射形状 (Shape)", description: "定义粒子初始生成区域半径与锥角扩散范围。" };
    case "forces":
      return { title: "力场 (Forces)", description: "施加重力加速度与卷曲噪声湍流扰动。" };
    case "collision":
      return { title: "碰撞 (Collision)", description: "基于全局 SDF 场执行弹性反弹与表面摩擦。" };
    case "render":
      return { title: "渲染输出 (Output)", description: "控制软粒子深度淡出与速度方向拉伸。" };
  }
}

/** Evaluates a smooth cubic Bezier curve between two node sockets for crisp SDF wire rendering. */
function sampleBezierWire(
  ax: number,
  ay: number,
  bx: number,
  by: number,
  steps = 14,
): readonly (readonly [number, number])[] {
  const dx = Math.max(32, Math.abs(bx - ax) * 0.5);
  const c1x = ax + dx;
  const c1y = ay;
  const c2x = bx - dx;
  const c2y = by;
  const pts: (readonly [number, number])[] = [];
  for (let i = 0; i <= steps; i++) {
    const t = i / steps;
    const u = 1 - t;
    const x = u * u * u * ax + 3 * u * u * t * c1x + 3 * u * t * t * c2x + t * t * t * bx;
    const y = u * u * u * ay + 3 * u * u * t * c1y + 3 * u * t * t * c2y + t * t * t * by;
    pts.push([x, y]);
  }
  return pts;
}

/**
 * Builds a Blender / Unreal Niagara-style GPU VFX node graph with smooth anti-aliased Bezier
 * connection wires, shadow-elevated cards, socket pins, and tabular numeric scrubbers.
 */
export function buildVfxGraphPanelUi(options: {
  readonly state: VfxGraphState;
  readonly rect: LayoutRect;
  readonly onMutate: () => void;
  readonly t: DesignTokens;
}): readonly UiNode[] {
  const { t } = options;
  const { state, rect } = options;
  const nodeW = 144;
  const nodeH = 88;
  const byId = new Map(state.nodes.map((n) => [n.id, n]));

  const wireStrokes: UiVectorStroke[] = [];
  const wireShadow = withAlpha(t.color.shadow.color, 0.55);
  for (const edge of state.edges) {
    const a = byId.get(edge.from);
    const b = byId.get(edge.to);
    if (!a || !b) continue;
    const ax = a.x + nodeW;
    const ay = a.y + 42;
    const bx = b.x;
    const by = b.y + 42;
    const curve = sampleBezierWire(ax, ay, bx, by);
    wireStrokes.push({ points: curve, width: 4.5, color: wireShadow });
    wireStrokes.push({ points: curve, width: 2.0, color: stageAccent(a.stage, t) });
  }

  const canvasChildren: UiNode[] = [];
  for (const node of state.nodes) {
    const selected = state.selectedNodeId === node.id;
    const accent = stageAccent(node.stage, t);
    const entries = Object.entries(node.params);
    canvasChildren.push({
      id: `vfx-card-${node.id}`,
      kind: "box",
      interactive: true,
      tooltip: stageTooltip(node.stage),
      style: {
        position: "absolute",
        left: Math.round(node.x),
        top: Math.round(node.y),
        width: nodeW,
        height: nodeH,
        borderRadius: t.radius.md,
        backgroundColor: t.color.surface.overlay,
        borderColor: selected ? t.color.focus.ring : t.color.border.default,
        borderWidth: selected ? 1.5 : 1,
        shadowBlur: selected ? 14 : 8,
        shadowOffsetY: 3,
        shadowColor: t.color.shadow.color,
        flexDirection: "column",
        overflow: "clip",
        cursor: "grab",
      },
      onPointerDown: () => {
        state.selectedNodeId = node.id;
        options.onMutate();
      },
      onDrag: (ev) => {
        node.x = Math.max(6, node.x + ev.dx);
        node.y = Math.max(6, node.y + ev.dy);
        options.onMutate();
      },
      children: [
        {
          id: `vfx-card-bar-${node.id}`,
          kind: "box",
          style: { width: "100%", height: 3, backgroundColor: accent },
        },
        {
          id: `vfx-card-hdr-${node.id}`,
          kind: "box",
          style: {
            width: "100%",
            height: 24,
            padding: [0, 8],
            flexDirection: "row",
            alignItems: "center",
            backgroundColor: t.color.surface.app,
          },
          children: [
            {
              id: `vfx-card-title-${node.id}`,
              kind: "text",
              text: node.title,
              style: {
                fontSize: t.type.body.fontSize,
                fontWeight: "semibold",
                color: t.color.text.primary,
              },
            },
          ],
        },
        ...entries.slice(0, 2).map(
          ([k, v]): UiNode => ({
            id: `vfx-card-param-${node.id}-${k}`,
            kind: "box",
            style: {
              width: "100%",
              height: 28,
              padding: [2, 8],
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
            },
            children: [
              {
                id: `vfx-card-k-${node.id}-${k}`,
                kind: "text",
                text: k,
                style: { fontSize: t.type.caption.fontSize, color: t.color.text.secondary },
              },
              buildDragNumber({
                id: `vfx-param-${node.id}-${k}`,
                value: v,
                step: Math.abs(v) > 10 ? 1 : 0.05,
                precision: Math.abs(v) > 10 ? 1 : 2,
                width: 62,
                onChange: (next) => {
                  node.params[k] = next;
                  options.onMutate();
                },
                t,
              }),
            ],
          }),
        ),
      ],
    });
  }

  return [
    {
      id: "vfx-graph-canvas",
      kind: "box",
      style: {
        position: "relative",
        width: rect.width,
        height: rect.height,
        backgroundColor: t.color.surface.app,
        overflow: "clip",
      },
      vectorPaths: wireStrokes,
      children: canvasChildren,
    },
  ];
}
