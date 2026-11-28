import type { Nullable, Optional } from "@icicle-engine/core";

/** Dimension value: fixed pixels, parent percentage (`"50%"`), or `"auto"`. */
export type DimensionValue = number | `${number}%` | "auto";

/** Four-side spacing: uniform number, `[vertical, horizontal]`, or `[top, right, bottom, left]`. */
export type Edges = number | readonly [number, number] | readonly [number, number, number, number];

export type FlexDirection = "row" | "column";
export type JustifyContent =
  | "start"
  | "center"
  | "end"
  | "space-between"
  | "space-around"
  | "space-evenly";
export type AlignItems = "start" | "center" | "end" | "stretch";
export type AlignSelf = "auto" | AlignItems;
export type PositionMode = "relative" | "absolute";
export type OverflowMode = "visible" | "clip";

export interface LayoutStyle {
  readonly flexDirection?: Optional<FlexDirection>;
  readonly width?: Optional<DimensionValue>;
  readonly height?: Optional<DimensionValue>;
  readonly minWidth?: Optional<DimensionValue>;
  readonly maxWidth?: Optional<DimensionValue>;
  readonly minHeight?: Optional<DimensionValue>;
  readonly maxHeight?: Optional<DimensionValue>;
  readonly flexGrow?: Optional<number>;
  readonly flexShrink?: Optional<number>;
  readonly flexBasis?: Optional<DimensionValue>;
  readonly justifyContent?: Optional<JustifyContent>;
  readonly alignItems?: Optional<AlignItems>;
  readonly alignSelf?: Optional<AlignSelf>;
  readonly padding?: Optional<Edges>;
  readonly margin?: Optional<Edges>;
  /** Uniform gap or `[rowGap, columnGap]`. */
  readonly gap?: Optional<number | readonly [number, number]>;
  readonly position?: Optional<PositionMode>;
  readonly top?: Optional<DimensionValue>;
  readonly right?: Optional<DimensionValue>;
  readonly bottom?: Optional<DimensionValue>;
  readonly left?: Optional<DimensionValue>;
  readonly overflow?: Optional<OverflowMode>;
  /** Optional `[scrollX, scrollY]` content scroll offset applied to flow children. */
  readonly scrollOffset?: Optional<readonly [number, number]>;
}

export interface LayoutNode {
  readonly id?: Optional<string>;
  readonly style?: Optional<LayoutStyle>;
  /** Returns intrinsic `[width, height]` when a dimension is `"auto"`. */
  readonly measure?: Optional<
    (availWidth: Optional<number>, availHeight: Optional<number>) => readonly [number, number]
  >;
  readonly children?: Optional<readonly LayoutNode[]>;
  readonly visible?: Optional<boolean>;
}

export interface LayoutRect {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

export interface ComputedLayout {
  readonly node: LayoutNode;
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
  readonly contentX: number;
  readonly contentY: number;
  readonly contentWidth: number;
  readonly contentHeight: number;
  readonly clipRect: Nullable<LayoutRect>;
  readonly children: readonly ComputedLayout[];
}

type ResolvedEdges = readonly [top: number, right: number, bottom: number, left: number];

const zeroEdges: ResolvedEdges = [0, 0, 0, 0];

function resolveEdges(edges: Optional<Edges>): ResolvedEdges {
  if (edges === undefined) return zeroEdges;
  if (typeof edges === "number") return [edges, edges, edges, edges];
  if (edges.length === 2) return [edges[0], edges[1], edges[0], edges[1]];
  return edges;
}

function resolveGap(gap: Optional<number | readonly [number, number]>): readonly [number, number] {
  if (gap === undefined) return [0, 0];
  if (typeof gap === "number") return [gap, gap];
  return gap;
}

function resolveDimension(
  value: Optional<DimensionValue>,
  reference: Optional<number>,
): Optional<number> {
  if (value === undefined || value === "auto") return undefined;
  if (typeof value === "number") return value;
  if (reference === undefined) return undefined;
  return Number.parseFloat(value) * 0.01 * reference;
}

function clampSize(value: number, minVal: Optional<number>, maxVal: Optional<number>): number {
  let result = value;
  if (maxVal !== undefined && result > maxVal) result = maxVal;
  if (minVal !== undefined && result < minVal) result = minVal;
  return Math.max(0, result);
}

/** Intersects two axis-aligned rectangles, clamping dimensions to non-negative values. */
export function intersectRects(a: Nullable<LayoutRect>, b: LayoutRect): LayoutRect {
  if (a === null) return b;
  const x0 = Math.max(a.x, b.x);
  const y0 = Math.max(a.y, b.y);
  const x1 = Math.min(a.x + a.width, b.x + b.width);
  const y1 = Math.min(a.y + a.height, b.y + b.height);
  return {
    x: x0,
    y: y0,
    width: Math.max(0, x1 - x0),
    height: Math.max(0, y1 - y0),
  };
}

/** Measures intrinsic `[width, height]` of `node` given optional available bounds. */
function measureIntrinsic(
  node: LayoutNode,
  availWidth: Optional<number>,
  availHeight: Optional<number>,
): readonly [number, number] {
  if (node.visible === false) return [0, 0];
  const style = node.style ?? {};
  const explicitW = resolveDimension(style.width, availWidth);
  const explicitH = resolveDimension(style.height, availHeight);
  const minW = resolveDimension(style.minWidth, availWidth);
  const maxW = resolveDimension(style.maxWidth, availWidth);
  const minH = resolveDimension(style.minHeight, availHeight);
  const maxH = resolveDimension(style.maxHeight, availHeight);

  if (explicitW !== undefined && explicitH !== undefined) {
    return [clampSize(explicitW, minW, maxW), clampSize(explicitH, minH, maxH)];
  }

  const [pt, pr, pb, pl] = resolveEdges(style.padding);
  let measuredW = explicitW;
  let measuredH = explicitH;

  if (node.measure) {
    const innerAvailW =
      explicitW !== undefined
        ? Math.max(0, explicitW - pl - pr)
        : availWidth !== undefined
          ? Math.max(0, availWidth - pl - pr)
          : undefined;
    const innerAvailH =
      explicitH !== undefined
        ? Math.max(0, explicitH - pt - pb)
        : availHeight !== undefined
          ? Math.max(0, availHeight - pt - pb)
          : undefined;
    const [mw, mh] = node.measure(innerAvailW, innerAvailH);
    if (measuredW === undefined) measuredW = mw + pl + pr;
    if (measuredH === undefined) measuredH = mh + pt + pb;
  } else {
    const children = (node.children ?? []).filter(
      (c) => c.visible !== false && c.style?.position !== "absolute",
    );
    const dir = style.flexDirection ?? "row";
    const isRow = dir === "row";
    const [rowGap, colGap] = resolveGap(style.gap);
    const mainGap = isRow ? colGap : rowGap;
    const innerW =
      explicitW !== undefined
        ? Math.max(0, explicitW - pl - pr)
        : availWidth !== undefined
          ? Math.max(0, availWidth - pl - pr)
          : undefined;
    const innerH =
      explicitH !== undefined
        ? Math.max(0, explicitH - pt - pb)
        : availHeight !== undefined
          ? Math.max(0, availHeight - pt - pb)
          : undefined;

    let mainSum = 0;
    let crossMax = 0;
    for (let i = 0; i < children.length; i++) {
      const child = children[i] as LayoutNode;
      const [mt, mr, mb, ml] = resolveEdges(child.style?.margin);
      const [cw, ch] = measureIntrinsic(child, innerW, innerH);
      const outerW = cw + ml + mr;
      const outerH = ch + mt + mb;
      if (isRow) {
        mainSum += outerW;
        if (outerH > crossMax) crossMax = outerH;
      } else {
        mainSum += outerH;
        if (outerW > crossMax) crossMax = outerW;
      }
    }
    if (children.length > 1) mainSum += mainGap * (children.length - 1);
    if (measuredW === undefined) measuredW = (isRow ? mainSum : crossMax) + pl + pr;
    if (measuredH === undefined) measuredH = (isRow ? crossMax : mainSum) + pt + pb;
  }

  return [clampSize(measuredW ?? 0, minW, maxW), clampSize(measuredH ?? 0, minH, maxH)];
}

interface FlexItem {
  readonly child: LayoutNode;
  readonly index: number;
  readonly margin: ResolvedEdges;
  readonly basis: number;
  readonly minMain: Optional<number>;
  readonly maxMain: Optional<number>;
  readonly grow: number;
  readonly shrink: number;
  mainSize: number;
  frozen: boolean;
}

function layoutNode(
  node: LayoutNode,
  x: number,
  y: number,
  width: number,
  height: number,
  parentClip: Nullable<LayoutRect>,
): ComputedLayout {
  const style = node.style ?? {};
  const [pt, pr, pb, pl] = resolveEdges(style.padding);
  const contentX = x + pl;
  const contentY = y + pt;
  const contentWidth = Math.max(0, width - pl - pr);
  const contentHeight = Math.max(0, height - pt - pb);
  const selfRect: LayoutRect = { x, y, width, height };
  const clipRect = style.overflow === "clip" ? intersectRects(parentClip, selfRect) : parentClip;

  const rawChildren = node.children ?? [];
  if (rawChildren.length === 0) {
    return {
      node,
      x,
      y,
      width,
      height,
      contentX,
      contentY,
      contentWidth,
      contentHeight,
      clipRect,
      children: [],
    };
  }

  const isRow = (style.flexDirection ?? "row") === "row";
  const [rowGap, colGap] = resolveGap(style.gap);
  const mainGap = isRow ? colGap : rowGap;
  const containerMain = isRow ? contentWidth : contentHeight;
  const containerCross = isRow ? contentHeight : contentWidth;
  const alignItems = style.alignItems ?? "stretch";
  const justifyContent = style.justifyContent ?? "start";

  const results = new Array<ComputedLayout>(rawChildren.length);
  const flexItems: FlexItem[] = [];
  const absIndices: number[] = [];

  for (let i = 0; i < rawChildren.length; i++) {
    const child = rawChildren[i] as LayoutNode;
    if (child.visible === false) {
      results[i] = {
        node: child,
        x: contentX,
        y: contentY,
        width: 0,
        height: 0,
        contentX,
        contentY,
        contentWidth: 0,
        contentHeight: 0,
        clipRect,
        children: [],
      };
      continue;
    }
    const cs = child.style ?? {};
    if (cs.position === "absolute") {
      absIndices.push(i);
      continue;
    }
    const margin = resolveEdges(cs.margin);
    const minMain = resolveDimension(isRow ? cs.minWidth : cs.minHeight, containerMain);
    const maxMain = resolveDimension(isRow ? cs.maxWidth : cs.maxHeight, containerMain);
    const basisVal =
      cs.flexBasis !== undefined && cs.flexBasis !== "auto"
        ? resolveDimension(cs.flexBasis, containerMain)
        : resolveDimension(isRow ? cs.width : cs.height, containerMain);
    let basis: number;
    if (basisVal !== undefined) {
      basis = basisVal;
    } else if ((cs.flexGrow ?? 0) > 0 && cs.flexBasis === undefined) {
      basis = 0;
    } else {
      const [iw, ih] = measureIntrinsic(child, contentWidth, contentHeight);
      basis = isRow ? iw : ih;
    }
    const clampedBasis = clampSize(basis, minMain, maxMain);
    const isScrollAxis =
      style.scrollOffset !== undefined &&
      ((isRow && style.scrollOffset[0] !== undefined) ||
        (!isRow && style.scrollOffset[1] !== undefined));
    flexItems.push({
      child,
      index: i,
      margin,
      basis,
      minMain,
      maxMain,
      grow: cs.flexGrow ?? 0,
      // Scroll containers must never compress their children along the scrollable axis.
      shrink: isScrollAxis ? 0 : (cs.flexShrink ?? 1),
      mainSize: clampedBasis,
      frozen: false,
    });
  }

  // Resolve flexible lengths iteratively so clamped min/max items redistribute leftover space.
  if (flexItems.length > 0) {
    const totalGaps = mainGap * (flexItems.length - 1);
    let totalMargins = 0;
    let initialMainSum = 0;
    for (const item of flexItems) {
      totalMargins += isRow ? item.margin[3] + item.margin[1] : item.margin[0] + item.margin[2];
      initialMainSum += item.basis;
    }
    const growing = initialMainSum + totalMargins + totalGaps < containerMain;

    for (const item of flexItems) {
      const factor = growing ? item.grow : item.shrink;
      if (factor <= 0) {
        item.mainSize = clampSize(item.basis, item.minMain, item.maxMain);
        item.frozen = true;
      } else {
        item.mainSize = item.basis;
      }
    }

    for (let iter = 0; iter < flexItems.length + 1; iter++) {
      let used = totalMargins + totalGaps;
      let weightSum = 0;
      let unfrozenCount = 0;
      for (const item of flexItems) {
        if (item.frozen) {
          used += item.mainSize;
        } else {
          used += item.basis;
          weightSum += growing ? item.grow : item.shrink * Math.max(item.basis, 0);
          unfrozenCount++;
        }
      }
      if (unfrozenCount === 0) break;
      const freeSpace = containerMain - used;
      if (weightSum <= 0 || Math.abs(freeSpace) < 1e-9) {
        for (const item of flexItems) {
          if (!item.frozen) {
            item.mainSize = clampSize(item.basis, item.minMain, item.maxMain);
            item.frozen = true;
          }
        }
        break;
      }

      let anyClamped = false;
      for (const item of flexItems) {
        if (item.frozen) continue;
        const weight = growing ? item.grow : item.shrink * Math.max(item.basis, 0);
        const target = item.basis + (freeSpace * weight) / weightSum;
        const clamped = clampSize(target, item.minMain, item.maxMain);
        item.mainSize = clamped;
        if (Math.abs(clamped - target) > 1e-9) {
          item.frozen = true;
          anyClamped = true;
        }
      }
      if (!anyClamped) break;
    }

    // Main-axis positioning according to justifyContent.
    let totalUsedMain = totalGaps;
    for (const item of flexItems) {
      const mMain = isRow ? item.margin[3] + item.margin[1] : item.margin[0] + item.margin[2];
      totalUsedMain += item.mainSize + mMain;
    }
    const leftover = Math.max(0, containerMain - totalUsedMain);
    let cursor = 0;
    let stepGap = mainGap;
    const count = flexItems.length;
    switch (justifyContent) {
      case "center":
        cursor = leftover * 0.5;
        break;
      case "end":
        cursor = leftover;
        break;
      case "space-between":
        if (count > 1) stepGap = mainGap + leftover / (count - 1);
        break;
      case "space-around":
        stepGap = mainGap + leftover / count;
        cursor = leftover / (count * 2);
        break;
      case "space-evenly":
        stepGap = mainGap + leftover / (count + 1);
        cursor = leftover / (count + 1);
        break;
      case "start":
        break;
    }

    for (const item of flexItems) {
      const cs = item.child.style ?? {};
      const [mt, mr, mb, ml] = item.margin;
      const mMainStart = isRow ? ml : mt;
      const mMainEnd = isRow ? mr : mb;
      const mCrossStart = isRow ? mt : ml;
      const mCrossEnd = isRow ? mb : mr;
      const align = cs.alignSelf && cs.alignSelf !== "auto" ? cs.alignSelf : alignItems;

      const minCross = resolveDimension(isRow ? cs.minHeight : cs.minWidth, containerCross);
      const maxCross = resolveDimension(isRow ? cs.maxHeight : cs.maxWidth, containerCross);
      const explicitCross = resolveDimension(isRow ? cs.height : cs.width, containerCross);

      let crossSize: number;
      if (explicitCross !== undefined) {
        crossSize = clampSize(explicitCross, minCross, maxCross);
      } else if (align === "stretch") {
        crossSize = clampSize(
          Math.max(0, containerCross - mCrossStart - mCrossEnd),
          minCross,
          maxCross,
        );
      } else {
        const availW = isRow
          ? item.mainSize
          : Math.max(0, containerCross - mCrossStart - mCrossEnd);
        const availH = isRow
          ? Math.max(0, containerCross - mCrossStart - mCrossEnd)
          : item.mainSize;
        const [iw, ih] = measureIntrinsic(item.child, availW, availH);
        crossSize = clampSize(isRow ? ih : iw, minCross, maxCross);
      }

      let crossOffset = mCrossStart;
      if (align === "center") {
        crossOffset = (containerCross - crossSize - mCrossStart - mCrossEnd) * 0.5 + mCrossStart;
      } else if (align === "end") {
        crossOffset = containerCross - crossSize - mCrossEnd;
      }

      const scrollX = style.scrollOffset?.[0] ?? 0;
      const scrollY = style.scrollOffset?.[1] ?? 0;
      const mainPos = cursor + mMainStart;
      const cx = contentX + (isRow ? mainPos : crossOffset) - scrollX;
      const cy = contentY + (isRow ? crossOffset : mainPos) - scrollY;
      const cw = isRow ? item.mainSize : crossSize;
      const ch = isRow ? crossSize : item.mainSize;

      results[item.index] = layoutNode(item.child, cx, cy, cw, ch, clipRect);
      cursor += mMainStart + item.mainSize + mMainEnd + stepGap;
    }
  }

  // Position absolute children relative to the parent's border box.
  for (const i of absIndices) {
    const child = rawChildren[i] as LayoutNode;
    const cs = child.style ?? {};
    const [mt, mr, mb, ml] = resolveEdges(cs.margin);
    const left = resolveDimension(cs.left, width);
    const right = resolveDimension(cs.right, width);
    const top = resolveDimension(cs.top, height);
    const bottom = resolveDimension(cs.bottom, height);
    const minW = resolveDimension(cs.minWidth, width);
    const maxW = resolveDimension(cs.maxWidth, width);
    const minH = resolveDimension(cs.minHeight, height);
    const maxH = resolveDimension(cs.maxHeight, height);
    const explicitW = resolveDimension(cs.width, width);
    const explicitH = resolveDimension(cs.height, height);

    const [iw, ih] =
      explicitW === undefined || explicitH === undefined
        ? measureIntrinsic(child, width, height)
        : [0, 0];

    let cw: number;
    if (explicitW !== undefined) {
      cw = clampSize(explicitW, minW, maxW);
    } else if (left !== undefined && right !== undefined) {
      cw = clampSize(width - left - right - ml - mr, minW, maxW);
    } else {
      cw = clampSize(iw, minW, maxW);
    }

    let ch: number;
    if (explicitH !== undefined) {
      ch = clampSize(explicitH, minH, maxH);
    } else if (top !== undefined && bottom !== undefined) {
      ch = clampSize(height - top - bottom - mt - mb, minH, maxH);
    } else {
      ch = clampSize(ih, minH, maxH);
    }

    const cx =
      left !== undefined
        ? x + left + ml
        : right !== undefined
          ? x + width - right - cw - mr
          : contentX + ml;
    const cy =
      top !== undefined
        ? y + top + mt
        : bottom !== undefined
          ? y + height - bottom - ch - mb
          : contentY + mt;

    results[i] = layoutNode(child, cx, cy, cw, ch, clipRect);
  }

  return {
    node,
    x,
    y,
    width,
    height,
    contentX,
    contentY,
    contentWidth,
    contentHeight,
    clipRect,
    children: results,
  };
}

/**
 * Computes a deterministic Flexbox layout tree for `root` inside `[viewportWidth, viewportHeight]`.
 */
export function computeLayout(
  root: LayoutNode,
  viewportWidth: number,
  viewportHeight: number,
): ComputedLayout {
  const style = root.style ?? {};
  const minW = resolveDimension(style.minWidth, viewportWidth);
  const maxW = resolveDimension(style.maxWidth, viewportWidth);
  const minH = resolveDimension(style.minHeight, viewportHeight);
  const maxH = resolveDimension(style.maxHeight, viewportHeight);
  const explicitW = resolveDimension(style.width, viewportWidth);
  const explicitH = resolveDimension(style.height, viewportHeight);
  const width = clampSize(explicitW ?? viewportWidth, minW, maxW);
  const height = clampSize(explicitH ?? viewportHeight, minH, maxH);
  return layoutNode(root, 0, 0, width, height, null);
}
