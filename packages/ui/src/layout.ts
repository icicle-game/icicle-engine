import type { Nullable, Optional } from "@icicle-engine/core";

/**
 * Dimension value: fixed pixels, parent percentage (`"50%"`), `"auto"`, or an intrinsic size: the
 * narrowest (`min-content`) or widest (`max-content`) the content lays out, or the space available
 * kept between the two (`fit-content`). On heights the intrinsic keywords mean the content's height.
 */
export type DimensionValue =
  | number
  | `${number}%`
  | "auto"
  | "min-content"
  | "max-content"
  | "fit-content";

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
/** `scroll` clips like `clip` and lets the content scroll along `scrollAxis`. */
export type OverflowMode = "visible" | "clip" | "scroll";
export type FlexWrap = "nowrap" | "wrap";
export type AlignContent = "start" | "center" | "end" | "stretch" | "space-between";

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
  readonly flexWrap?: Optional<FlexWrap>;
  /** How wrapped lines share the cross size; `stretch` by default. */
  readonly alignContent?: Optional<AlignContent>;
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
  /**
   * The axes an `overflow: "scroll"` box scrolls along; `y` by default. The position is the UI
   * tree's state, not style.
   */
  readonly scrollAxis?: Optional<"x" | "y" | "both">;
}

/**
 * How a measured node may use the width it gets: `exact` fills it, `at-most` stays within it,
 * and the content modes ignore it for the node's intrinsic widths.
 */
export type MeasureMode = "exact" | "at-most" | "min-content" | "max-content";

export interface LayoutNode {
  readonly id?: Optional<string>;
  readonly style?: Optional<LayoutStyle>;
  /** Returns intrinsic `[width, height]` when a dimension is `"auto"`. */
  readonly measure?: Optional<
    (availableWidth: Optional<number>, mode: MeasureMode) => readonly [number, number]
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
  /** How far the content reaches from the box's origin, padding included; at least the box. */
  readonly scrollWidth: number;
  readonly scrollHeight: number;
  readonly clipRect: Nullable<LayoutRect>;
  readonly children: readonly ComputedLayout[];
}

type ResolvedEdges = readonly [top: number, right: number, bottom: number, left: number];

const zeroEdges: ResolvedEdges = [0, 0, 0, 0];

/** `[top, right, bottom, left]` of padding or margin written in any of its shorthands. */
export function resolveEdges(edges: Optional<Edges>): ResolvedEdges {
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
  if (typeof value === "number") return value;
  if (value === undefined || !value.endsWith("%") || reference === undefined) return undefined;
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

type IntrinsicKeyword = "min-content" | "max-content" | "fit-content";

/** `fit` sizes to the available width; the content modes ignore it. */
type SizingMode = "fit" | "min-content" | "max-content";

function isKeyword(value: Optional<DimensionValue>): value is IntrinsicKeyword {
  return value === "min-content" || value === "max-content" || value === "fit-content";
}

const contentCache = new WeakMap<LayoutNode, Map<string, readonly [number, number]>>();

/**
 * The border-box size of `node`'s content, leaving out its own width and height: `innerWidth` is
 * the content-box width it may use (`exact` when that width is definite).
 */
function contentSize(
  node: LayoutNode,
  innerWidth: Optional<number>,
  innerHeight: Optional<number>,
  mode: SizingMode,
  exact: boolean,
): readonly [number, number] {
  const cacheKey = `${innerWidth}|${innerHeight}|${mode}|${exact}`;
  let cached = contentCache.get(node);
  const hit = cached?.get(cacheKey);
  if (hit) return hit;
  const style = node.style ?? {};
  const [pt, pr, pb, pl] = resolveEdges(style.padding);
  let size: readonly [number, number];
  if (node.measure) {
    const measureMode: MeasureMode =
      mode !== "fit"
        ? mode
        : innerWidth === undefined
          ? "max-content"
          : exact
            ? "exact"
            : "at-most";
    const [mw, mh] = node.measure(mode === "fit" ? innerWidth : undefined, measureMode);
    size = [mw + pl + pr, mh + pt + pb];
  } else {
    const children = (node.children ?? []).filter(
      (c) => c.visible !== false && c.style?.position !== "absolute",
    );
    const isRow = (style.flexDirection ?? "row") === "row";
    const [rowGap, colGap] = resolveGap(style.gap);
    const mainGap = isRow ? colGap : rowGap;
    // shortcut: only rows wrap when measured; a wrapping column measures as one line.
    const lineLimit =
      !isRow || style.flexWrap !== "wrap" || mode === "max-content"
        ? Number.POSITIVE_INFINITY
        : mode === "min-content"
          ? 0
          : (innerWidth ?? Number.POSITIVE_INFINITY);
    let mainMax = 0;
    let crossSum = 0;
    let lineMain = 0;
    let lineBreak = 0;
    let lineCross = 0;
    let lineCount = 0;
    for (const child of children) {
      const [mt, mr, mb, ml] = resolveEdges(child.style?.margin);
      const [cw, ch] = measureIntrinsic(child, innerWidth, innerHeight, mode);
      const outerMain = isRow ? cw + ml + mr : ch + mt + mb;
      const outerCross = isRow ? ch + mt + mb : cw + ml + mr;
      // Lines break where layout breaks them: by each child's hypothetical width, not its content's.
      const breakMain = Number.isFinite(lineLimit)
        ? hypotheticalWidth(child, cw, innerWidth) + ml + mr
        : outerMain;
      if (lineCount > 0 && lineBreak + mainGap + breakMain <= lineLimit + 1e-9) {
        lineMain += mainGap + outerMain;
        lineBreak += mainGap + breakMain;
        lineCross = Math.max(lineCross, outerCross);
        continue;
      }
      if (lineCount > 0) crossSum += lineCross + (isRow ? rowGap : colGap);
      mainMax = Math.max(mainMax, lineMain);
      lineMain = outerMain;
      lineBreak = breakMain;
      lineCross = outerCross;
      lineCount++;
    }
    mainMax = Math.max(mainMax, lineMain);
    crossSum += lineCross;
    size = [(isRow ? mainMax : crossSum) + pl + pr, (isRow ? crossSum : mainMax) + pt + pb];
  }
  if (!cached) {
    cached = new Map();
    contentCache.set(node, cached);
  }
  cached.set(cacheKey, size);
  return size;
}

/** A row item's width before it grows or shrinks, as layout breaks wrapping lines by it. */
function hypotheticalWidth(node: LayoutNode, content: number, reference: Optional<number>): number {
  const cs = node.style ?? {};
  const set =
    cs.flexBasis !== undefined && cs.flexBasis !== "auto"
      ? widthOf(node, cs.flexBasis, reference)
      : widthOf(node, cs.width, reference);
  const basis = set ?? ((cs.flexGrow ?? 0) > 0 && cs.flexBasis === undefined ? 0 : content);
  return clampSize(
    basis,
    widthOf(node, cs.minWidth, reference),
    widthOf(node, cs.maxWidth, reference),
  );
}

/** A width: fixed, a share of `reference`, or one of the node's intrinsic widths. */
function widthOf(
  node: LayoutNode,
  value: Optional<DimensionValue>,
  reference: Optional<number>,
  mode: SizingMode = "fit",
): Optional<number> {
  if (!isKeyword(value)) return resolveDimension(value, reference);
  const min = () => contentSize(node, undefined, undefined, "min-content", false)[0];
  const max = () => contentSize(node, undefined, undefined, "max-content", false)[0];
  if (value === "min-content") return min();
  if (value === "max-content") return max();
  if (mode === "min-content") return min();
  if (reference === undefined || mode === "max-content") return max();
  return Math.min(max(), Math.max(min(), reference));
}

/** A height: fixed, a share of `reference`, or, for any intrinsic keyword, the content's height at `width`. */
function heightOf(
  node: LayoutNode,
  value: Optional<DimensionValue>,
  reference: Optional<number>,
  width: Optional<number>,
): Optional<number> {
  if (!isKeyword(value)) return resolveDimension(value, reference);
  const [, pr, , pl] = resolveEdges(node.style?.padding);
  const inner = width === undefined ? undefined : Math.max(0, width - pl - pr);
  return contentSize(node, inner, undefined, "fit", inner !== undefined)[1];
}

/** Measures the `[width, height]` `node` takes given optional available bounds. */
function measureIntrinsic(
  node: LayoutNode,
  availWidth: Optional<number>,
  availHeight: Optional<number>,
  mode: SizingMode = "fit",
): readonly [number, number] {
  if (node.visible === false) return [0, 0];
  const style = node.style ?? {};
  const explicitW = widthOf(node, style.width, availWidth, mode);
  const minW = widthOf(node, style.minWidth, availWidth, mode);
  const maxW = widthOf(node, style.maxWidth, availWidth, mode);
  const explicitH = isKeyword(style.height)
    ? undefined
    : resolveDimension(style.height, availHeight);
  const minH = isKeyword(style.minHeight)
    ? undefined
    : resolveDimension(style.minHeight, availHeight);
  const maxH = isKeyword(style.maxHeight)
    ? undefined
    : resolveDimension(style.maxHeight, availHeight);
  const contentBoundsH = isKeyword(style.minHeight) || isKeyword(style.maxHeight);

  if (explicitW !== undefined && explicitH !== undefined && !contentBoundsH) {
    return [clampSize(explicitW, minW, maxW), clampSize(explicitH, minH, maxH)];
  }

  const [pt, pr, pb, pl] = resolveEdges(style.padding);
  const inner = (outer: Optional<number>, a: number, b: number) =>
    outer === undefined ? undefined : Math.max(0, outer - a - b);
  const innerH = inner(explicitH ?? availHeight, pt, pb);
  const ownMode = explicitW === undefined ? mode : "fit";
  const innerW = ownMode === "fit" ? inner(explicitW ?? availWidth, pl, pr) : undefined;
  let [width, height] = contentSize(node, innerW, innerH, ownMode, explicitW !== undefined);
  if (explicitW !== undefined) width = explicitW;
  const clamped = clampSize(width, minW, maxW);
  // A width bound changes where the content wraps, so it measures again at the bounded width.
  if (clamped !== width) height = contentSize(node, inner(clamped, pl, pr), innerH, "fit", true)[1];
  const contentHeight = height;
  if (explicitH !== undefined) height = explicitH;
  return [
    clamped,
    clampSize(
      height,
      isKeyword(style.minHeight) ? contentHeight : minH,
      isKeyword(style.maxHeight) ? contentHeight : maxH,
    ),
  ];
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
  readonly align: AlignItems;
  stretch: boolean;
  crossSize: number;
  minCross: Optional<number>;
  maxCross: Optional<number>;
}

function sameRect(a: Nullable<LayoutRect>, b: Nullable<LayoutRect>): boolean {
  if (a === null || b === null) return a === b;
  return a.x === b.x && a.y === b.y && a.width === b.width && a.height === b.height;
}

/** Each node's last layout; the same node in the same box and clip lays out the same. */
const layoutCache = new WeakMap<
  LayoutNode,
  { readonly parentClip: Nullable<LayoutRect>; readonly layout: ComputedLayout }
>();

function layoutNode(
  node: LayoutNode,
  x: number,
  y: number,
  width: number,
  height: number,
  parentClip: Nullable<LayoutRect>,
): ComputedLayout {
  const last = layoutCache.get(node);
  if (
    last &&
    last.layout.x === x &&
    last.layout.y === y &&
    last.layout.width === width &&
    last.layout.height === height &&
    sameRect(last.parentClip, parentClip)
  ) {
    return last.layout;
  }
  const layout = layoutFresh(node, x, y, width, height, parentClip);
  layoutCache.set(node, { parentClip, layout });
  return layout;
}

function layoutFresh(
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
  const overflow = style.overflow ?? "visible";
  const clipRect = overflow === "visible" ? parentClip : intersectRects(parentClip, selfRect);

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
      scrollWidth: width,
      scrollHeight: height,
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
        scrollWidth: 0,
        scrollHeight: 0,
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
    // A column child's heights are measured at the width it will most likely get.
    const columnWidth = isRow
      ? undefined
      : (widthOf(child, cs.width, containerCross) ??
        Math.max(0, containerCross - margin[1] - margin[3]));
    const mainOf = (value: Optional<DimensionValue>) =>
      isRow
        ? widthOf(child, value, containerMain)
        : heightOf(child, value, containerMain, columnWidth);
    const minMain = mainOf(isRow ? cs.minWidth : cs.minHeight);
    const maxMain = mainOf(isRow ? cs.maxWidth : cs.maxHeight);
    const basisVal =
      cs.flexBasis !== undefined && cs.flexBasis !== "auto"
        ? mainOf(cs.flexBasis)
        : mainOf(isRow ? cs.width : cs.height);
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
    const axis = style.scrollAxis ?? "y";
    const isScrollAxis = overflow === "scroll" && (axis === "both" || axis === (isRow ? "x" : "y"));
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
      align: cs.alignSelf && cs.alignSelf !== "auto" ? cs.alignSelf : alignItems,
      stretch: false,
      crossSize: 0,
      minCross: undefined,
      maxCross: undefined,
    });
  }

  const mainMargins = (item: FlexItem) =>
    isRow ? item.margin[3] + item.margin[1] : item.margin[0] + item.margin[2];
  const crossMargins = (item: FlexItem) =>
    isRow ? item.margin[0] + item.margin[2] : item.margin[3] + item.margin[1];

  // Wrapping breaks lines by each item's hypothetical main size.
  const wraps = style.flexWrap === "wrap";
  const lines: FlexItem[][] = [];
  let lineMain = 0;
  for (const item of flexItems) {
    const line = lines[lines.length - 1];
    const outer = item.mainSize + mainMargins(item);
    if (line && (!wraps || lineMain + mainGap + outer <= containerMain + 1e-9)) {
      line.push(item);
      lineMain += mainGap + outer;
    } else {
      lines.push([item]);
      lineMain = outer;
    }
  }

  /** Resolves flexible lengths iteratively so clamped min/max items redistribute leftover space. */
  const resolveLine = (line: readonly FlexItem[]): void => {
    const totalGaps = mainGap * (line.length - 1);
    let totalMargins = 0;
    let initialMainSum = 0;
    for (const item of line) {
      totalMargins += mainMargins(item);
      initialMainSum += item.basis;
    }
    const growing = initialMainSum + totalMargins + totalGaps < containerMain;

    for (const item of line) {
      const factor = growing ? item.grow : item.shrink;
      if (factor <= 0) {
        item.mainSize = clampSize(item.basis, item.minMain, item.maxMain);
        item.frozen = true;
      } else {
        item.mainSize = item.basis;
      }
    }

    for (let iter = 0; iter < line.length + 1; iter++) {
      let used = totalMargins + totalGaps;
      let weightSum = 0;
      let unfrozenCount = 0;
      for (const item of line) {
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
        for (const item of line) {
          if (!item.frozen) {
            item.mainSize = clampSize(item.basis, item.minMain, item.maxMain);
            item.frozen = true;
          }
        }
        break;
      }

      let anyClamped = false;
      for (const item of line) {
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
  };

  /** Cross sizes: fixed, measured at the resolved main size, or stretched to the line later. */
  const sizeCross = (item: FlexItem): void => {
    const cs = item.child.style ?? {};
    const crossOf = (value: Optional<DimensionValue>) =>
      isRow
        ? heightOf(item.child, value, containerCross, item.mainSize)
        : widthOf(item.child, value, containerCross);
    item.minCross = crossOf(isRow ? cs.minHeight : cs.minWidth);
    item.maxCross = crossOf(isRow ? cs.maxHeight : cs.maxWidth);
    const explicitCross = crossOf(isRow ? cs.height : cs.width);
    item.stretch = explicitCross === undefined && item.align === "stretch";
    if (explicitCross !== undefined) {
      item.crossSize = clampSize(explicitCross, item.minCross, item.maxCross);
    } else if (!item.stretch || wraps) {
      const room = Math.max(0, containerCross - crossMargins(item));
      const [iw, ih] = measureIntrinsic(
        item.child,
        isRow ? item.mainSize : room,
        isRow ? room : item.mainSize,
      );
      item.crossSize = clampSize(isRow ? ih : iw, item.minCross, item.maxCross);
    }
  };

  const lineCross: number[] = [];
  for (const line of lines) {
    resolveLine(line);
    let cross = 0;
    for (const item of line) {
      sizeCross(item);
      cross = Math.max(cross, item.crossSize + crossMargins(item));
    }
    lineCross.push(wraps ? cross : containerCross);
  }

  let crossCursor = 0;
  let crossStep = isRow ? rowGap : colGap;
  if (wraps && lines.length > 0) {
    const used = lineCross.reduce((sum, c) => sum + c, 0) + crossStep * (lines.length - 1);
    const free = Math.max(0, containerCross - used);
    switch (style.alignContent ?? "stretch") {
      case "center":
        crossCursor = free / 2;
        break;
      case "end":
        crossCursor = free;
        break;
      case "space-between":
        if (lines.length > 1) crossStep += free / (lines.length - 1);
        break;
      case "stretch":
        for (let i = 0; i < lineCross.length; i++) {
          lineCross[i] = (lineCross[i] as number) + free / lines.length;
        }
        break;
      case "start":
        break;
    }
  }

  lines.forEach((line, lineIndex) => {
    const lineSize = lineCross[lineIndex] as number;
    // Main-axis positioning according to justifyContent.
    let totalUsedMain = mainGap * (line.length - 1);
    for (const item of line) totalUsedMain += item.mainSize + mainMargins(item);
    const leftover = Math.max(0, containerMain - totalUsedMain);
    let cursor = 0;
    let stepGap = mainGap;
    const count = line.length;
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

    for (const item of line) {
      const [mt, mr, mb, ml] = item.margin;
      const mMainStart = isRow ? ml : mt;
      const mMainEnd = isRow ? mr : mb;
      const mCrossStart = isRow ? mt : ml;
      const mCrossEnd = isRow ? mb : mr;
      const crossSize = item.stretch
        ? clampSize(Math.max(0, lineSize - mCrossStart - mCrossEnd), item.minCross, item.maxCross)
        : item.crossSize;

      let crossOffset = mCrossStart;
      if (item.align === "center") {
        crossOffset = (lineSize - crossSize - mCrossStart - mCrossEnd) * 0.5 + mCrossStart;
      } else if (item.align === "end") {
        crossOffset = lineSize - crossSize - mCrossEnd;
      }
      crossOffset += crossCursor;

      const mainPos = cursor + mMainStart;
      const cx = contentX + (isRow ? mainPos : crossOffset);
      const cy = contentY + (isRow ? crossOffset : mainPos);
      const cw = isRow ? item.mainSize : crossSize;
      const ch = isRow ? crossSize : item.mainSize;

      results[item.index] = layoutNode(item.child, cx, cy, cw, ch, clipRect);
      cursor += mMainStart + item.mainSize + mMainEnd + stepGap;
    }
    crossCursor += lineSize + crossStep;
  });

  // Position absolute children relative to the parent's border box.
  for (const i of absIndices) {
    const child = rawChildren[i] as LayoutNode;
    const cs = child.style ?? {};
    const [mt, mr, mb, ml] = resolveEdges(cs.margin);
    const left = resolveDimension(cs.left, width);
    const right = resolveDimension(cs.right, width);
    const top = resolveDimension(cs.top, height);
    const bottom = resolveDimension(cs.bottom, height);
    const minW = widthOf(child, cs.minWidth, width);
    const maxW = widthOf(child, cs.maxWidth, width);
    const explicitW = widthOf(child, cs.width, width);
    const knownW =
      explicitW ??
      (left !== undefined && right !== undefined ? width - left - right - ml - mr : undefined);
    const minH = heightOf(child, cs.minHeight, height, knownW);
    const maxH = heightOf(child, cs.maxHeight, height, knownW);
    const explicitH = heightOf(child, cs.height, height, knownW);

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

  let right = x + width - pr;
  let bottom = y + height - pb;
  rawChildren.forEach((child, i) => {
    const box = results[i] as ComputedLayout;
    if (child.visible === false) return;
    const [, mr, mb] = resolveEdges(child.style?.margin);
    right = Math.max(right, box.x + box.width + mr);
    bottom = Math.max(bottom, box.y + box.height + mb);
  });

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
    scrollWidth: right + pr - x,
    scrollHeight: bottom + pb - y,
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
  const minW = widthOf(root, style.minWidth, viewportWidth);
  const maxW = widthOf(root, style.maxWidth, viewportWidth);
  const explicitW = widthOf(root, style.width, viewportWidth);
  const width = clampSize(explicitW ?? viewportWidth, minW, maxW);
  const minH = heightOf(root, style.minHeight, viewportHeight, width);
  const maxH = heightOf(root, style.maxHeight, viewportHeight, width);
  const explicitH = heightOf(root, style.height, viewportHeight, width);
  const height = clampSize(explicitH ?? viewportHeight, minH, maxH);
  return layoutNode(root, 0, 0, width, height, null);
}
