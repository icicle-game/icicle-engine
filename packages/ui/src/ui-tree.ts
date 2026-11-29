import type { HostFontFamily, HostFontWeight, Nullable, Optional } from "@icicle-engine/core";
import {
  type ComputedLayout,
  computeLayout,
  type LayoutNode,
  type LayoutRect,
  type LayoutStyle,
} from "./layout.ts";

/** sRGB RGBA color with components in `[0, 1]`. */
export type UiColor = readonly [number, number, number, number];

export type UiNodeKind = "box" | "text" | "image" | "button" | "input";

/** Anti-aliased GPU vector polyline stroke drawn in node-local coordinates `(0..width, 0..height)`. */
export interface UiVectorStroke {
  readonly points: readonly (readonly [number, number])[];
  readonly width?: Optional<number>;
  readonly color?: Optional<UiColor>;
  readonly closed?: Optional<boolean>;
}

/** Anti-aliased GPU filled SDF triangle drawn in node-local coordinates `(0..width, 0..height)`. */
export interface UiVectorTriangle {
  readonly points: readonly [
    readonly [number, number],
    readonly [number, number],
    readonly [number, number],
  ];
  readonly color: UiColor;
}

/** Nine-slice border insets in pixels relative to the source texture. */
export interface UiNineSlice {
  readonly left: number;
  readonly top: number;
  readonly right: number;
  readonly bottom: number;
  readonly texWidth?: Optional<number>;
  readonly texHeight?: Optional<number>;
}

export interface UiStyle extends LayoutStyle {
  readonly backgroundColor?: Optional<UiColor>;
  readonly hoverBackgroundColor?: Optional<UiColor>;
  readonly activeBackgroundColor?: Optional<UiColor>;
  readonly focusBorderColor?: Optional<UiColor>;
  readonly borderColor?: Optional<UiColor>;
  readonly borderWidth?: Optional<number>;
  readonly borderRadius?: Optional<number>;
  readonly shadowBlur?: Optional<number>;
  readonly shadowOffsetY?: Optional<number>;
  readonly shadowColor?: Optional<UiColor>;
  /** Subtle top-edge inner highlight intensity `[0, 1]` for tactile studio buttons and panels. */
  readonly topHighlight?: Optional<number>;
  /** Real-time GPU frosted-glass backdrop blur strength `[0, 1]` over the live 3D framebuffer. */
  readonly backdropBlur?: Optional<number>;
  /** Analytical 3D lit sphere preview parameters (`shadingModel`: 0=PBR, 1=Unlit, 2=Toon). */
  readonly materialSphere?: Optional<{
    readonly metallic: number;
    readonly roughness: number;
    readonly shadingModel: 0 | 1 | 2;
  }>;
  readonly opacity?: Optional<number>;
  readonly zIndex?: Optional<number>;
  readonly color?: Optional<UiColor>;
  readonly fontSize?: Optional<number>;
  readonly fontFamily?: Optional<HostFontFamily>;
  readonly fontWeight?: Optional<HostFontWeight>;
  readonly textAlign?: Optional<"left" | "center" | "right">;
  readonly lineHeight?: Optional<number>;
  readonly cursor?: Optional<string>;
  readonly nineSlice?: Optional<UiNineSlice>;
  readonly uvRect?: Optional<readonly [number, number, number, number]>;
}

export interface UiPointerEvent {
  readonly nodeId: string;
  readonly x: number;
  readonly y: number;
  readonly button: number;
  readonly modifiers: number;
}

export interface UiDragEvent extends UiPointerEvent {
  readonly dx: number;
  readonly dy: number;
  readonly startX: number;
  readonly startY: number;
}

export interface UiWheelEvent {
  readonly nodeId: string;
  readonly x: number;
  readonly y: number;
  readonly dx: number;
  readonly dy: number;
  readonly modifiers: number;
}

/** Hover explanation / documentation tooltip attached to any UI node. */
export interface UiTooltip {
  /** Short localized term or title shown in the tooltip header. */
  readonly title: string;
  /** Concise explanation or usage hint shown below the title. */
  readonly description?: Optional<string>;
  /** Optional keyboard shortcut badge (e.g. `"W"`, `"F5"`, `"Ctrl+Z"`). */
  readonly shortcut?: Optional<string>;
  /** Optional engine API / component / documentation reference. */
  readonly doc?: Optional<string>;
}

export interface UiNode {
  readonly id: string;
  readonly kind: UiNodeKind;
  style?: Optional<UiStyle>;
  text?: Optional<string>;
  placeholder?: Optional<string>;
  tooltip?: Optional<UiTooltip>;
  texture?: Optional<GPUTexture>;
  /**
   * For an image node: the Window Texture of another App on the Shared Device to show, looked up
   * each frame through `Host.windowTextures`; stretched to the node until the Window has its size.
   */
  windowTexture?: Optional<{ readonly app: string; readonly window: string }>;
  /** Optional GPU anti-aliased vector strokes drawn inside this node's bounds. */
  vectorPaths?: Optional<readonly UiVectorStroke[]>;
  /** Optional GPU anti-aliased SDF filled triangles drawn inside this node's bounds. */
  vectorTriangles?: Optional<readonly UiVectorTriangle[]>;
  interactive?: Optional<boolean>;
  /** When true, non-primary (middle/right) pointer-down events pass through to interactive nodes behind this one. */
  primaryButtonOnly?: Optional<boolean>;
  focusable?: Optional<boolean>;
  disabled?: Optional<boolean>;
  visible?: Optional<boolean>;
  children?: Optional<UiNode[]>;
  onClick?: Optional<(event: UiPointerEvent) => void>;
  onRightClick?: Optional<(event: UiPointerEvent) => void>;
  onPointerDown?: Optional<(event: UiPointerEvent) => void>;
  onPointerUp?: Optional<(event: UiPointerEvent) => void>;
  onDrag?: Optional<(event: UiDragEvent) => void>;
  onWheel?: Optional<(event: UiWheelEvent) => void>;
  onChange?: Optional<(value: string) => void>;
  onSubmit?: Optional<(value: string) => void>;
  onFocus?: Optional<() => void>;
  onBlur?: Optional<() => void>;
}

export interface LaidOutUiNode {
  readonly node: UiNode;
  readonly parent: Nullable<LaidOutUiNode>;
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
  readonly contentX: number;
  readonly contentY: number;
  readonly contentWidth: number;
  readonly contentHeight: number;
  readonly clipRect: Nullable<LayoutRect>;
  readonly effectiveOpacity: number;
  readonly zIndex: number;
  readonly treeOrder: number;
}

export type TextMeasurer = (
  text: string,
  fontSize: number,
  family?: HostFontFamily,
  weight?: HostFontWeight,
) => readonly [number, number];

/** Default monospace-ish text measurement used when no font measurer is provided. */
export const defaultMeasureText: TextMeasurer = (text, fontSize) => {
  if (text.length === 0) return [0, fontSize];
  const lines = text.split("\n");
  let maxUnits = 0;
  for (const line of lines) {
    let units = 0;
    for (const ch of line) {
      units += (ch.codePointAt(0) ?? 0) > 0xff ? 1.0 : 0.6;
    }
    if (units > maxUnits) maxUnits = units;
  }
  return [maxUnits * fontSize, lines.length * fontSize * 1.25];
};

/** Whether a UI node receives pointer events by default or explicitly. */
export function isUiInteractive(node: UiNode): boolean {
  if (node.visible === false || node.disabled === true) return false;
  if (node.interactive !== undefined) return node.interactive;
  return (
    node.kind === "button" ||
    node.kind === "input" ||
    node.onClick !== undefined ||
    node.onRightClick !== undefined ||
    node.onPointerDown !== undefined ||
    node.onDrag !== undefined
  );
}

/** Whether a UI node can hold keyboard/IME focus. */
export function isUiFocusable(node: UiNode): boolean {
  if (node.visible === false || node.disabled === true) return false;
  if (node.focusable !== undefined) return node.focusable;
  return node.kind === "input" || node.kind === "button";
}

function pointInRect(x: number, y: number, rect: LayoutRect): boolean {
  return x >= rect.x && x < rect.x + rect.width && y >= rect.y && y < rect.y + rect.height;
}

/**
 * Retained UI node hierarchy with deterministic Flexbox layout, paint-order flattening, and
 * clip-aware hit testing.
 */
export class UiTree {
  root: UiNode;
  width: number;
  height: number;
  scale: number;
  #paintList: LaidOutUiNode[] = [];
  #byId: Map<string, LaidOutUiNode> = new Map();

  constructor(root: UiNode, width = 0, height = 0, scale = 1) {
    this.root = root;
    this.width = width;
    this.height = height;
    this.scale = Math.max(0.5, Math.min(2.5, scale));
  }

  setViewport(width: number, height: number): void {
    this.width = width;
    this.height = height;
  }

  setScale(scale: number): void {
    this.scale = Math.max(0.5, Math.min(2.5, scale));
  }

  get paintList(): readonly LaidOutUiNode[] {
    return this.#paintList;
  }

  layout(measureText: TextMeasurer = defaultMeasureText): readonly LaidOutUiNode[] {
    const mapToLayout = (node: UiNode): LayoutNode => {
      const hasText = node.kind === "text" || node.kind === "button" || node.kind === "input";
      const measure =
        hasText && (node.children === undefined || node.children.length === 0)
          ? () => {
              const fontSize = node.style?.fontSize ?? 14;
              const str = node.text ?? node.placeholder ?? "";
              return measureText(str, fontSize, node.style?.fontFamily, node.style?.fontWeight);
            }
          : undefined;
      return {
        id: node.id,
        style: node.style,
        visible: node.visible,
        ...(measure ? { measure } : {}),
        children: node.children?.map(mapToLayout),
      };
    };

    const computed = computeLayout(mapToLayout(this.root), this.width, this.height);
    const flat: LaidOutUiNode[] = [];
    const byId = new Map<string, LaidOutUiNode>();
    let order = 0;

    const collect = (
      node: UiNode,
      parent: Nullable<LaidOutUiNode>,
      box: ComputedLayout,
      parentOpacity: number,
      inheritedZ: number,
    ): void => {
      if (node.visible === false) return;
      const opacity = parentOpacity * (node.style?.opacity ?? 1);
      const zIndex = node.style?.zIndex ?? inheritedZ;
      const entry: LaidOutUiNode = {
        node,
        parent,
        x: box.x,
        y: box.y,
        width: box.width,
        height: box.height,
        contentX: box.contentX,
        contentY: box.contentY,
        contentWidth: box.contentWidth,
        contentHeight: box.contentHeight,
        clipRect: box.clipRect,
        effectiveOpacity: opacity,
        zIndex,
        treeOrder: order++,
      };
      flat.push(entry);
      byId.set(node.id, entry);
      const children = node.children ?? [];
      for (let i = 0; i < children.length; i++) {
        const child = children[i];
        const childBox = box.children[i];
        if (child && childBox) collect(child, entry, childBox, opacity, zIndex);
      }
    };

    collect(this.root, null, computed, 1, 0);
    flat.sort((a, b) => a.zIndex - b.zIndex || a.treeOrder - b.treeOrder);
    this.#paintList = flat;
    this.#byId = byId;
    return flat;
  }

  findLayout(id: string): Optional<LaidOutUiNode> {
    return this.#byId.get(id);
  }

  findNode(id: string): Optional<UiNode> {
    const laid = this.#byId.get(id);
    if (laid) return laid.node;
    const walk = (n: UiNode): Optional<UiNode> => {
      if (n.id === id) return n;
      for (const c of n.children ?? []) {
        const found = walk(c);
        if (found) return found;
      }
      return undefined;
    };
    return walk(this.root);
  }

  /**
   * Returns the top-most interactive UI node at `(x, y)` in reverse paint order, respecting
   * ancestor `overflow: "clip"` rectangles.
   */
  hitTest(x: number, y: number, predicate?: (node: UiNode) => boolean): Optional<LaidOutUiNode> {
    for (let i = this.#paintList.length - 1; i >= 0; i--) {
      const entry = this.#paintList[i] as LaidOutUiNode;
      if (entry.node.visible === false || entry.node.disabled === true) continue;
      if (predicate ? !predicate(entry.node) : !isUiInteractive(entry.node)) continue;
      if (entry.clipRect !== null && !pointInRect(x, y, entry.clipRect)) continue;
      if (pointInRect(x, y, entry)) return entry;
    }
    return undefined;
  }

  /**
   * Resolves the tooltip-bearing node under `(x, y)` by finding the top-most visible visual or
   * interactive element (respecting clip bounds and opaque z-index blockers) and walking up its
   * ancestor chain for the nearest `tooltip`. Includes disabled buttons and non-interactive labels.
   */
  hitTestTooltip(x: number, y: number): Optional<LaidOutUiNode> {
    const hasNonInteractiveAncestor = (entry: LaidOutUiNode): boolean => {
      let cur: Nullable<LaidOutUiNode> = entry;
      while (cur !== null) {
        if (cur.node.interactive === false) return true;
        cur = cur.parent;
      }
      return false;
    };
    for (let i = this.#paintList.length - 1; i >= 0; i--) {
      const entry = this.#paintList[i] as LaidOutUiNode;
      const node = entry.node;
      if (node.visible === false || entry.effectiveOpacity <= 0) continue;
      if (entry.clipRect !== null && !pointInRect(x, y, entry.clipRect)) continue;
      if (!pointInRect(x, y, entry)) continue;
      if (hasNonInteractiveAncestor(entry)) continue;
      const bgAlpha = node.style?.backgroundColor?.[3] ?? 0;
      const blocks =
        node.tooltip !== undefined ||
        node.kind === "text" ||
        node.kind === "button" ||
        node.kind === "input" ||
        node.interactive === true ||
        bgAlpha >= 0.05;
      if (!blocks) continue;
      let cur: Nullable<LaidOutUiNode> = entry;
      while (cur !== null) {
        if (cur.node.tooltip !== undefined) return cur;
        cur = cur.parent;
      }
      return undefined;
    }
    return undefined;
  }
}
