import type { Nullable, Optional } from "@icicle-engine/core";
import type { LayoutRect } from "./layout.ts";
import { darkEditorTheme, type UiTheme } from "./theme.ts";
import type { UiColor, UiNode } from "./ui-tree.ts";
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
        title: "Spawn Emitter",
        stage: "spawn",
        x: 16,
        y: 18,
        params: { rate: 120, burst: 48 },
      },
      {
        id: "vfx-shape",
        title: "Cone Shape",
        stage: "shape",
        x: 176,
        y: 18,
        params: { radius: 0.35, angle: 0.45 },
      },
      {
        id: "vfx-forces",
        title: "Forces & Curl",
        stage: "forces",
        x: 336,
        y: 18,
        params: { gravityY: -9.8, turbulence: 2.2 },
      },
      {
        id: "vfx-collision",
        title: "Global SDF Hit",
        stage: "collision",
        x: 496,
        y: 18,
        params: { bounce: 0.62, friction: 0.18 },
      },
      {
        id: "vfx-render",
        title: "Additive Sprite",
        stage: "render",
        x: 656,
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

function stageAccent(stage: VfxGraphNode["stage"], theme: UiTheme): UiColor {
  switch (stage) {
    case "spawn":
      return theme.success;
    case "shape":
      return theme.accent;
    case "forces":
      return theme.warning;
    case "collision":
      return theme.danger;
    case "render":
      return [0.68, 0.42, 0.96, 1];
  }
}

/** Builds an interactive GPU VFX node-graph editor panel with draggable module cards and live parameter scrubbers. */
export function buildVfxGraphPanelUi(options: {
  readonly state: VfxGraphState;
  readonly rect: LayoutRect;
  readonly onMutate: () => void;
  readonly theme?: Optional<UiTheme>;
}): readonly UiNode[] {
  const theme = options.theme ?? darkEditorTheme;
  const { state, rect } = options;
  const nodeW = 138;
  const nodeH = 74;
  const byId = new Map(state.nodes.map((n) => [n.id, n]));

  const canvasChildren: UiNode[] = [];

  // Render orthogonal connector wires between linked VFX stages.
  for (let i = 0; i < state.edges.length; i++) {
    const edge = state.edges[i] as VfxGraphEdge;
    const a = byId.get(edge.from);
    const b = byId.get(edge.to);
    if (!a || !b) continue;
    const ax = a.x + nodeW;
    const ay = a.y + 34;
    const bx = b.x;
    const by = b.y + 34;
    const minX = Math.min(ax, bx);
    const spanX = Math.max(4, Math.abs(bx - ax));
    canvasChildren.push({
      id: `vfx-edge-h-${i}`,
      kind: "box",
      style: {
        position: "absolute",
        left: Math.round(minX),
        top: Math.round(ay),
        width: Math.round(spanX),
        height: 2,
        backgroundColor: theme.accent,
      },
    });
    if (Math.abs(by - ay) > 2) {
      canvasChildren.push({
        id: `vfx-edge-v-${i}`,
        kind: "box",
        style: {
          position: "absolute",
          left: Math.round(bx - 1),
          top: Math.round(Math.min(ay, by)),
          width: 2,
          height: Math.round(Math.abs(by - ay)),
          backgroundColor: theme.accent,
        },
      });
    }
  }

  // Render draggable VFX module cards.
  for (const node of state.nodes) {
    const selected = state.selectedNodeId === node.id;
    const accent = stageAccent(node.stage, theme);
    const entries = Object.entries(node.params);
    canvasChildren.push({
      id: `vfx-card-${node.id}`,
      kind: "box",
      interactive: true,
      style: {
        position: "absolute",
        left: Math.round(node.x),
        top: Math.round(node.y),
        width: nodeW,
        height: nodeH,
        borderRadius: theme.radiusMd,
        backgroundColor: theme.bgSurface,
        borderColor: selected ? theme.borderFocus : theme.border,
        borderWidth: selected ? 2 : 1,
        flexDirection: "column",
        overflow: "clip",
        cursor: "grab",
      },
      onPointerDown: () => {
        state.selectedNodeId = node.id;
        options.onMutate();
      },
      onDrag: (ev) => {
        node.x = Math.max(4, node.x + ev.dx);
        node.y = Math.max(4, node.y + ev.dy);
        options.onMutate();
      },
      children: [
        {
          id: `vfx-card-hdr-${node.id}`,
          kind: "box",
          style: {
            width: "100%",
            height: 20,
            padding: [3, 6],
            backgroundColor: accent,
          },
          children: [
            {
              id: `vfx-card-title-${node.id}`,
              kind: "text",
              text: node.title,
              style: { fontSize: theme.fontSizeSm, color: [0.05, 0.06, 0.08, 1] },
            },
          ],
        },
        ...entries.slice(0, 2).map(
          ([k, v]): UiNode => ({
            id: `vfx-card-param-${node.id}-${k}`,
            kind: "box",
            style: {
              width: "100%",
              height: 24,
              padding: [2, 6],
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
            },
            children: [
              {
                id: `vfx-card-k-${node.id}-${k}`,
                kind: "text",
                text: k,
                style: { fontSize: 10, color: theme.textSecondary },
              },
              buildDragNumber({
                id: `vfx-param-${node.id}-${k}`,
                value: v,
                step: Math.abs(v) > 10 ? 1 : 0.05,
                precision: Math.abs(v) > 10 ? 1 : 2,
                width: 58,
                onChange: (next) => {
                  node.params[k] = next;
                  options.onMutate();
                },
                theme,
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
        backgroundColor: theme.bgCanvas,
        overflow: "clip",
      },
      children: canvasChildren,
    },
  ];
}
