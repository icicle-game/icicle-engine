import type { Optional } from "@icicle-engine/core";
import type { FontMetrics, ShapedGlyph, ShapeStyle } from "./engine.ts";
import { type LineBreak, lineBreaks } from "./line-break.ts";

/** How text is shaped and how tall its lines are; sizes are logical pixels. */
export interface TextStyle extends ShapeStyle {
  lineHeight: number;
}

/** A run of text with its own style on top of the layout's, as a colored word or a link. */
export interface TextSpan {
  text: string;
  style?: Optional<Partial<TextStyle>>;
  decoration?: Optional<"underline" | "composition">;
}

export interface TextLayoutOptions {
  /** Lines wrap or truncate past this many logical pixels; unbounded when absent. */
  maxWidth?: Optional<number>;
  /** `none` (the default) breaks only at line separators; `anywhere` breaks at any grapheme. */
  wrap?: Optional<"none" | "word" | "anywhere">;
  maxLines?: Optional<number>;
  /** What truncated text ends with; `ellipsis` (the default) cuts its end, `ellipsis-middle` its middle. */
  overflow?: Optional<"clip" | "ellipsis" | "ellipsis-middle">;
  align?: Optional<"start" | "center" | "end">;
}

export interface Rect {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

/** A laid-out line; `start` and `end` are UTF-16 indices, `end` before any line separator. */
export interface TextLine {
  readonly baseline: number;
  readonly width: number;
  readonly start: number;
  readonly end: number;
}

/** A glyph to draw: its pen position and baseline in logical pixels from the layout's top left. */
export interface PositionedGlyph {
  readonly instance: number;
  readonly glyph: number;
  readonly x: number;
  readonly y: number;
  /** The logical font size of its span. */
  readonly size: number;
  readonly line: number;
  readonly span: number;
}

export interface TextLayout {
  readonly width: number;
  readonly height: number;
  readonly lineCount: number;
  /** Lines were dropped by `maxLines` or a line is wider than `maxWidth`. */
  readonly truncated: boolean;
  /** The widest piece the wrap mode cannot break. */
  readonly minContentWidth: number;
  /** The width without wrapping. */
  readonly maxContentWidth: number;
  readonly lines: readonly TextLine[];
  readonly glyphs: readonly PositionedGlyph[];
  /** The caret before the grapheme at the index: one logical pixel wide, the line's height. */
  caretRect(index: number): Rect;
  /** The grapheme boundary nearest to the point. */
  hitTest(x: number, y: number): number;
  /** One rectangle per line the range covers. */
  selectionRects(start: number, end: number): readonly Rect[];
}

/** What the layout needs of the Text Engine. */
export interface Shaper {
  shape(text: string, style: ShapeStyle): readonly ShapedGlyph[];
  metrics(instance: number): FontMetrics;
  /** The Face Instance of the family's primary Face, whose metrics place the baseline. */
  primary(style: ShapeStyle): number;
}

const segmenter = new Intl.Segmenter(undefined, { granularity: "grapheme" });
const epsilon = 1e-6;
const separators = /[^\n\r\u2028]+/g;
const isSpace = (c: Optional<string>): boolean => c === " " || c === "\t";

interface Line {
  start: number;
  /** Before the line separator, after any spaces the line ends with. */
  end: number;
  /** Before the spaces the line ends with. */
  visibleEnd: number;
  /** Ended by wrapping rather than a line separator or the end of the text. */
  soft: boolean;
  cut?: Optional<{
    headEnd: number;
    tailStart: number;
    span: number;
    glyphs: readonly ShapedGlyph[];
    width: number;
  }>;
}

interface Glyph {
  readonly shaped: ShapedGlyph;
  readonly span: number;
  /** Advance and offsets in logical pixels. */
  readonly advance: number;
  readonly dx: number;
  readonly dy: number;
}

/** Shapes, wraps and truncates text into lines of positioned glyphs. */
export function layoutText(
  shaper: Shaper,
  content: string | readonly TextSpan[],
  style: TextStyle,
  options: TextLayoutOptions = {},
): TextLayout {
  const spans: readonly TextSpan[] =
    typeof content === "string"
      ? [{ text: content }]
      : content.length > 0
        ? content
        : [{ text: "" }];
  const styles = spans.map((s): TextStyle => ({ ...style, ...s.style }) as TextStyle);
  const text = spans.map((s) => s.text).join("");
  const n = text.length;
  const { maxWidth, maxLines } = options;
  const wrap = maxWidth === undefined ? "none" : (options.wrap ?? "none");
  const overflow = options.overflow ?? "ellipsis";

  const upem = new Map<number, number>();
  const scale = (instance: number, size: number): number => {
    let u = upem.get(instance);
    if (u === undefined) {
      u = shaper.metrics(instance).upem;
      upem.set(instance, u);
    }
    return size / u;
  };

  const boundary = new Uint8Array(n + 1);
  for (const { index } of segmenter.segment(text)) boundary[index] = 1;
  boundary[n] = 1;
  const nextBoundary = (i: number): number => {
    let j = i + 1;
    while (j < n && !boundary[j]) j++;
    return Math.min(j, n);
  };
  const snap = (i: number): number => {
    let j = Math.max(0, Math.min(n, Math.floor(i)));
    while (j > 0 && !boundary[j]) j--;
    return j;
  };

  // Shape each span between line separators; spread each cluster's advance over its graphemes.
  const spanAt = new Uint32Array(n);
  const advance = new Float64Array(n);
  const glyphs: Glyph[] = [];
  let offset = 0;
  for (const [s, span] of spans.entries()) {
    const spanStyle = styles[s] as TextStyle;
    spanAt.fill(s, offset, offset + span.text.length);
    for (const chunk of span.text.matchAll(separators)) {
      const from = offset + chunk.index;
      const to = from + chunk[0].length;
      const shaped = shaper.shape(chunk[0], spanStyle);
      const clusterAdvance = new Map<number, number>();
      for (const g of shaped) {
        const k = scale(g.instance, spanStyle.size);
        const cluster = from + g.cluster;
        glyphs.push({
          shaped: { ...g, cluster },
          span: s,
          advance: g.xAdvance * k,
          dx: g.xOffset * k,
          dy: g.yOffset * k,
        });
        clusterAdvance.set(cluster, (clusterAdvance.get(cluster) ?? 0) + g.xAdvance * k);
      }
      const starts = [...clusterAdvance.keys()].sort((a, b) => a - b);
      for (const [c, start] of starts.entries()) {
        const end = starts[c + 1] ?? to;
        const graphemes: number[] = [];
        for (let i = start; i < end; i++) if (boundary[i]) graphemes.push(i);
        if (graphemes.length === 0) graphemes.push(start);
        const share = (clusterAdvance.get(start) as number) / graphemes.length;
        for (const i of graphemes) advance[i] = (advance[i] as number) + share;
      }
    }
    offset += span.text.length;
  }
  const prefix = new Float64Array(n + 1);
  for (let i = 0; i < n; i++) prefix[i + 1] = (prefix[i] as number) + (advance[i] as number);
  const width = (a: number, b: number): number => (prefix[b] as number) - (prefix[a] as number);
  const trim = (a: number, b: number): number => {
    let e = b;
    while (e > a && isSpace(text[e - 1])) e--;
    return e;
  };
  const end: LineBreak = { index: n, required: true };
  /** Where the line that ends at the opportunity stops: before its line separator. */
  const stopOf = (op: LineBreak): number => {
    const b = op.index;
    if (!op.required || op === end) return b;
    return text[b - 1] === "\n" && text[b - 2] === "\r" ? b - 2 : b - 1;
  };

  const breaks = lineBreaks(text, style.lang);
  const required = breaks.filter((b) => b.required);
  let opportunities: readonly LineBreak[];
  if (wrap === "none") opportunities = [...required, end];
  else if (wrap === "word") opportunities = [...breaks, end];
  else {
    const anywhere: LineBreak[] = [];
    for (let i = 1; i <= n; i++) {
      const hard = required.find((b) => b.index === i);
      if (hard) anywhere.push(hard);
      else if (i < n && boundary[i] && !/[\n\r\u2028]/.test(text[i] as string)) {
        anywhere.push({ index: i, required: false });
      }
    }
    opportunities = [...anywhere, end];
  }

  // Greedy: a line takes the last opportunity that fits; a piece wider than the line breaks
  // between graphemes.
  const lines: Line[] = [];
  const limit = maxLines ?? Number.POSITIVE_INFINITY;
  let start = 0;
  let fit = -1;
  for (let k = 0; k < opportunities.length && lines.length <= limit; ) {
    const op = opportunities[k] as LineBreak;
    const stop = stopOf(op);
    const visible = trim(start, stop);
    let fits =
      maxWidth === undefined || wrap === "none" || width(start, visible) <= maxWidth + epsilon;
    if (!fits && fit <= start) {
      let cut = nextBoundary(start);
      while (cut < visible && width(start, nextBoundary(cut)) <= (maxWidth as number) + epsilon) {
        cut = nextBoundary(cut);
      }
      if (cut >= visible) fits = true;
      else {
        lines.push({ start, end: cut, visibleEnd: cut, soft: true });
        start = cut;
        continue;
      }
    }
    if (fits) {
      if (op.required) {
        lines.push({ start, end: stop, visibleEnd: visible, soft: false });
        start = op.index;
        fit = -1;
      } else fit = op.index;
      k++;
      continue;
    }
    lines.push({ start, end: fit, visibleEnd: trim(start, fit), soft: true });
    start = fit;
    fit = -1;
  }

  let truncated = lines.length > limit;
  if (truncated) lines.length = limit;
  const spanOf = (line: Line): number =>
    spanAt[Math.min(Math.max(line.visibleEnd - 1, line.start), n - 1)] ?? 0;
  const lineWidth = (line: Line): number =>
    line.cut
      ? width(line.start, line.cut.headEnd) +
        line.cut.width +
        width(line.cut.tailStart, line.visibleEnd)
      : width(line.start, line.visibleEnd);
  for (const [i, line] of lines.entries()) {
    const over = maxWidth !== undefined && width(line.start, line.visibleEnd) > maxWidth + epsilon;
    const last = truncated && i === lines.length - 1;
    if (!over && !last) continue;
    truncated = true;
    if (overflow === "clip") continue;
    const span = spanOf(line);
    const ellipsis = shaper.shape("…", styles[span] as TextStyle);
    const size = (styles[span] as TextStyle).size;
    const ellipsisWidth = ellipsis.reduce((w, g) => w + g.xAdvance * scale(g.instance, size), 0);
    const budget = (maxWidth ?? Number.POSITIVE_INFINITY) - ellipsisWidth + epsilon;
    let headEnd = line.visibleEnd;
    let tailStart = line.visibleEnd;
    if (over && overflow === "ellipsis-middle") {
      headEnd = line.start;
      while (headEnd < line.visibleEnd && width(line.start, nextBoundary(headEnd)) <= budget / 2) {
        headEnd = nextBoundary(headEnd);
      }
      tailStart = headEnd;
      while (
        tailStart < line.visibleEnd &&
        width(tailStart, line.visibleEnd) > budget - width(line.start, headEnd)
      ) {
        tailStart = nextBoundary(tailStart);
      }
    } else {
      while (headEnd > line.start && width(line.start, trim(line.start, headEnd)) > budget) {
        headEnd = snap(headEnd - 1);
      }
      headEnd = trim(line.start, headEnd);
    }
    line.cut = { headEnd, tailStart, span, glyphs: ellipsis, width: ellipsisWidth };
  }

  // Vertical metrics: the tallest span on the line sets its height and baseline.
  const boxes = lines.map((line) => {
    const first = spanAt[Math.min(line.start, n - 1)] ?? 0;
    const last = spanAt[Math.min(Math.max(line.end - 1, line.start), n - 1)] ?? 0;
    let height = 0;
    for (let s = first; s <= last; s++)
      height = Math.max(height, (styles[s] as TextStyle).lineHeight);
    let ascent = 0;
    for (let s = first; s <= last; s++) {
      const st = styles[s] as TextStyle;
      const m = shaper.metrics(shaper.primary(st));
      const a = (m.ascender * st.size) / m.upem;
      const d = (m.descender * st.size) / m.upem;
      ascent = Math.max(ascent, (height - (a + d)) / 2 + a);
    }
    return { height, ascent };
  });
  const widths = lines.map(lineWidth);
  const layoutWidth = Math.max(0, ...widths);
  const box = maxWidth ?? layoutWidth;
  const alignment = { start: 0, center: 0.5, end: 1 }[options.align ?? "start"];
  const tops: number[] = [];
  let y = 0;
  for (const b of boxes) {
    tops.push(y);
    y += b.height;
  }
  const xs = widths.map((w) => Math.max(0, (box - w) * alignment));

  const out: PositionedGlyph[] = [];
  const outLines: TextLine[] = [];
  for (const [l, line] of lines.entries()) {
    const baseline = (tops[l] as number) + (boxes[l] as { ascent: number }).ascent;
    let pen = xs[l] as number;
    const emit = (g: Glyph): void => {
      const { instance, glyph } = g.shaped;
      const size = (styles[g.span] as TextStyle).size;
      out.push({ instance, glyph, x: pen + g.dx, y: baseline - g.dy, size, line: l, span: g.span });
      pen += g.advance;
    };
    const range = (a: number, b: number): void => {
      for (const g of glyphs) if (g.shaped.cluster >= a && g.shaped.cluster < b) emit(g);
    };
    const { cut } = line;
    range(line.start, cut?.headEnd ?? line.visibleEnd);
    if (cut) {
      const size = (styles[cut.span] as TextStyle).size;
      for (const g of cut.glyphs) {
        const k = scale(g.instance, size);
        emit({
          shaped: g,
          span: cut.span,
          advance: g.xAdvance * k,
          dx: g.xOffset * k,
          dy: g.yOffset * k,
        });
      }
      range(cut.tailStart, line.visibleEnd);
    }
    outLines.push({ baseline, width: widths[l] as number, start: line.start, end: line.end });
  }

  // Min-content is the widest piece between opportunities; max-content the widest hard line.
  const pieces = (ops: readonly LineBreak[]): number => {
    let widest = 0;
    let from = 0;
    for (const op of ops) {
      const stop = stopOf(op);
      widest = Math.max(widest, width(from, trim(from, stop)));
      from = op.index;
    }
    return widest;
  };
  const maxContentWidth = pieces([...required, end]);
  const minContentWidth =
    options.wrap === "anywhere"
      ? Math.max(0, ...Array.from(advance))
      : options.wrap === "word"
        ? pieces([...breaks, end])
        : maxContentWidth;

  const lineOf = (index: number): number => {
    let l = 0;
    while (l + 1 < lines.length && (lines[l + 1] as Line).start <= index) l++;
    return l;
  };
  const caretX = (l: number, index: number): number => {
    const line = lines[l] as Line;
    const i = Math.max(line.start, Math.min(line.end, index));
    const x = xs[l] as number;
    const { cut } = line;
    if (!cut || i <= cut.headEnd) return x + width(line.start, i);
    const head = width(line.start, cut.headEnd) + cut.width;
    return i >= cut.tailStart ? x + head + width(cut.tailStart, i) : x + head;
  };
  const rect = (l: number, x0: number, x1: number): Rect => ({
    x: x0,
    y: tops[l] as number,
    width: x1 - x0,
    height: (boxes[l] as { height: number }).height,
  });

  return {
    width: layoutWidth,
    height: y,
    lineCount: lines.length,
    truncated,
    minContentWidth,
    maxContentWidth,
    lines: outLines,
    glyphs: out,
    caretRect(index) {
      const i = snap(index);
      const l = lineOf(i);
      const x = caretX(l, i);
      return rect(l, x, x + 1);
    },
    hitTest(x, y) {
      let l = 0;
      while (l + 1 < lines.length && y >= (tops[l + 1] as number)) l++;
      const line = lines[l] as Line;
      const stop = line.soft ? line.visibleEnd : line.end;
      let best = line.start;
      let distance = Number.POSITIVE_INFINITY;
      for (let i = line.start; i <= stop; i = i < n ? nextBoundary(i) : i + 1) {
        if (!boundary[i] || (line.cut && i > line.cut.headEnd && i < line.cut.tailStart)) continue;
        const d = Math.abs(caretX(l, i) - x);
        if (d < distance) {
          best = i;
          distance = d;
        }
      }
      return best;
    },
    selectionRects(from, to) {
      const a = snap(Math.min(from, to));
      const b = snap(Math.max(from, to));
      const rects: Rect[] = [];
      for (const [l, line] of lines.entries()) {
        const s = Math.max(a, line.start);
        const e = Math.min(b, line.end);
        if (s < e) rects.push(rect(l, caretX(l, s), caretX(l, e)));
      }
      return rects;
    },
  };
}
