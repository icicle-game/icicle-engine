import type { Optional } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import {
  type ComputedLayout,
  computeLayout,
  type LayoutNode,
  type LayoutStyle,
  type MeasureMode,
} from "./layout.ts";

describe("flexbox layout engine", () => {
  test("row layout distributes flexGrow, gap, padding, and margin deterministically", () => {
    const tree: LayoutNode = {
      id: "root",
      style: {
        width: 300,
        height: 100,
        flexDirection: "row",
        padding: 10,
        gap: 10,
      },
      children: [
        { id: "fixed", style: { width: 50, height: 40 } },
        { id: "grow1", style: { flexGrow: 1, height: 40 } },
        { id: "grow2", style: { flexGrow: 2, height: 40, margin: [0, 5, 0, 5] } },
      ],
    };

    const result = computeLayout(tree, 300, 100);
    // Inner width = 300 - 20 = 280.
    // Fixed = 50, gaps = 2 * 10 = 20, margin on grow2 = 10 -> remaining = 280 - 50 - 20 - 10 = 200.
    // grow1 = 200 * (1/3), grow2 = 200 * (2/3).
    const [fixed, grow1, grow2] = result.children;
    expect(fixed).toMatchObject({ x: 10, y: 10, width: 50, height: 40 });
    expect(grow1?.x).toBeCloseTo(70, 5);
    expect(grow1?.width).toBeCloseTo(200 / 3, 5);
    expect(grow2?.x).toBeCloseTo(70 + 200 / 3 + 10 + 5, 5);
    expect(grow2?.width).toBeCloseTo(400 / 3, 5);
  });

  test("column layout shrinks children respecting flexShrink, flexBasis, and min/max bounds", () => {
    const tree: LayoutNode = {
      id: "root",
      style: { width: 200, height: 100, flexDirection: "column" },
      children: [
        { id: "a", style: { flexBasis: 80, flexShrink: 1, minHeight: 50 } },
        { id: "b", style: { flexBasis: 80, flexShrink: 2, maxHeight: 60 } },
      ],
    };

    const result = computeLayout(tree, 200, 100);
    // Overflow = 160 - 100 = 60.
    // Weighted shrink: a = 80*1 = 80, b = 80*2 = 160 (total 240).
    // a wants 80 - 60*(80/240) = 60 (>= minHeight 50), b wants 80 - 60*(160/240) = 40.
    const [a, b] = result.children;
    expect(a?.height).toBeCloseTo(60, 5);
    expect(b?.y).toBeCloseTo(60, 5);
    expect(b?.height).toBeCloseTo(40, 5);
    // Cross-axis default stretch gives full width 200.
    expect(a?.width).toBe(200);
    expect(b?.width).toBe(200);

    // Now test clamping at minHeight when overflow is extreme.
    const clamped: LayoutNode = {
      id: "root",
      style: { width: 200, height: 70, flexDirection: "column" },
      children: [
        { id: "a", style: { flexBasis: 80, flexShrink: 1, minHeight: 55 } },
        { id: "b", style: { flexBasis: 80, flexShrink: 1, minHeight: 0 } },
      ],
    };
    const r2 = computeLayout(clamped, 200, 70);
    expect(r2.children[0]?.height).toBeCloseTo(55, 5);
    expect(r2.children[1]?.height).toBeCloseTo(15, 5);
  });

  test("percentage dimensions, justifyContent modes, and alignItems/alignSelf work accurately", () => {
    const modes = [
      ["start", [0, 30]],
      ["center", [25, 55]],
      ["end", [50, 80]],
      ["space-between", [0, 80]],
      ["space-around", [15, 65]],
      ["space-evenly", [20, 60]],
    ] as const;

    for (const [justifyContent, [x0, x1]] of modes) {
      const tree: LayoutNode = {
        style: {
          width: 100,
          height: 50,
          flexDirection: "row",
          justifyContent,
          alignItems: "center",
          gap: justifyContent.startsWith("space-") ? 0 : 10,
        },
        children: [
          { style: { width: "20%", height: 20 } },
          { style: { width: 20, height: 10, alignSelf: "end" } },
        ],
      };
      const out = computeLayout(tree, 100, 50);
      expect(out.children[0]?.x).toBeCloseTo(x0, 5);
      expect(out.children[0]?.y).toBeCloseTo(15, 5);
      expect(out.children[0]?.width).toBeCloseTo(20, 5);
      expect(out.children[1]?.x).toBeCloseTo(x1, 5);
      expect(out.children[1]?.y).toBeCloseTo(40, 5);
    }
  });

  test("absolute positioning resolves top/right/bottom/left and excludes node from flex flow", () => {
    const tree: LayoutNode = {
      style: { width: 200, height: 120, flexDirection: "row", padding: 10 },
      children: [
        { id: "flow", style: { width: 40, height: 30 } },
        {
          id: "badge",
          style: { position: "absolute", right: 12, bottom: 8, width: 24, height: 16 },
        },
        {
          id: "inset",
          style: { position: "absolute", top: 10, right: 20, bottom: 30, left: 40 },
        },
      ],
    };

    const out = computeLayout(tree, 200, 120);
    expect(out.children[0]).toMatchObject({ x: 10, y: 10, width: 40, height: 30 });
    expect(out.children[1]).toMatchObject({ x: 164, y: 96, width: 24, height: 16 });
    expect(out.children[2]).toMatchObject({ x: 40, y: 10, width: 140, height: 80 });
  });

  test("overflow clip intersects nested clipRects and preserves bit-exact determinism across runs", () => {
    const makeTree = (): LayoutNode => ({
      style: { width: 200, height: 200, overflow: "clip", padding: 20, flexDirection: "column" },
      children: [
        {
          style: { width: 100, height: 100, overflow: "clip" },
          children: [
            {
              style: { position: "absolute", left: 60, top: 60, width: 80, height: 80 },
            },
          ],
        },
      ],
    });

    const a = computeLayout(makeTree(), 200, 200);
    const b = computeLayout(makeTree(), 200, 200);
    expect(a.clipRect).toEqual({ x: 0, y: 0, width: 200, height: 200 });
    expect(a.children[0]?.clipRect).toEqual({ x: 20, y: 20, width: 100, height: 100 });
    // Grandchild inherits intersected parent clip rect even though its own box overflows to (80..160).
    expect(a.children[0]?.children[0]?.clipRect).toEqual({ x: 20, y: 20, width: 100, height: 100 });
    expect(a.children[0]?.children[0]?.x).toBe(80);
    expect(a.children[0]?.children[0]?.y).toBe(80);
    expect(JSON.stringify(a)).toBe(JSON.stringify(b));
  });

  test("intrinsic measure callback sizes text leaf nodes when dimensions are auto", () => {
    const tree: LayoutNode = {
      style: { width: 200, height: 100, flexDirection: "row", alignItems: "start" },
      children: [
        {
          id: "label",
          measure: () => [72, 18],
        },
      ],
    };
    const out = computeLayout(tree, 200, 100);
    expect(out.children[0]).toMatchObject({ x: 0, y: 0, width: 72, height: 18 });
  });

  test("measure gets the inner width: exact for a fixed width, at-most for an auto one", () => {
    const calls: unknown[] = [];
    const measure = (width: Optional<number>, mode: MeasureMode) => {
      calls.push([width, mode]);
      return [10, 10] as const;
    };
    computeLayout(
      {
        style: { width: 200, height: 100, flexDirection: "row", alignItems: "start" },
        children: [
          { measure, style: { padding: 5 } },
          { measure, style: { width: 50, height: "auto", padding: 5 } },
        ],
      },
      200,
      100,
    );
    expect(calls).toContainEqual([190, "at-most"]);
    expect(calls).toContainEqual([40, "exact"]);
    expect(calls.every((c) => (c as [unknown, MeasureMode])[1] !== undefined)).toBe(true);
  });
});

/**
 * Monospace words, 10 px per character and 10 px per line, wrapping at spaces: min-content is the
 * longest word, max-content the whole line.
 */
function words(text: string): NonNullable<LayoutNode["measure"]> {
  const list = text.split(" ");
  const lines = (width: number): number[] => {
    const out: number[] = [];
    for (const word of list) {
      const last = out.length - 1;
      const joined = last >= 0 ? (out[last] as number) + 10 + word.length * 10 : Number.NaN;
      if (joined <= width) out[last] = joined;
      else out.push(word.length * 10);
    }
    return out;
  };
  return (width, mode) => {
    const at =
      mode === "min-content"
        ? Math.max(...list.map((w) => w.length * 10))
        : mode === "max-content" || width === undefined
          ? Number.POSITIVE_INFINITY
          : width;
    const laid = lines(at);
    const widest = Math.max(...laid);
    return [mode === "exact" && width !== undefined ? width : widest, laid.length * 10];
  };
}

describe("intrinsic sizes", () => {
  const sized = (width: LayoutStyle["width"], available: number) =>
    computeLayout(
      {
        style: { width: available, height: 100, flexDirection: "column", alignItems: "start" },
        children: [{ style: { width }, measure: words("aa bbbb c") }],
      },
      200,
      100,
    ).children[0];

  test("min-content and max-content widths are the node's narrowest and widest layouts", () => {
    expect(sized("min-content", 200)).toMatchObject({ width: 40, height: 30 });
    expect(sized("max-content", 30)).toMatchObject({ width: 90, height: 10 });
  });

  test("fit-content takes the space it has, between min-content and max-content", () => {
    expect(sized("fit-content", 200)).toMatchObject({ width: 90, height: 10 });
    expect(sized("fit-content", 60)).toMatchObject({ width: 60, height: 20 });
    expect(sized("fit-content", 20)).toMatchObject({ width: 40, height: 30 });
  });

  test("a row's min-content width is its children's added up, gaps and padding included", () => {
    const out = computeLayout(
      {
        style: { width: 300, height: 50, flexDirection: "row", alignItems: "start" },
        children: [
          {
            style: { width: "min-content", flexDirection: "row", gap: 5, padding: [0, 2] },
            children: [{ measure: words("aa bbb") }, { measure: words("cccc d") }],
          },
        ],
      },
      300,
      50,
    );
    expect(out.children[0]?.width).toBe(30 + 5 + 40 + 4);
  });

  test("minWidth min-content keeps a shrinking label from going narrower than its longest word", () => {
    const out = computeLayout(
      {
        style: { width: 50, height: 50, flexDirection: "row", alignItems: "start" },
        children: [
          { style: { width: 40 } },
          { style: { minWidth: "min-content" }, measure: words("aa bbbb") },
          { measure: words("cc") },
        ],
      },
      50,
      50,
    );
    expect(out.children[1]?.width).toBe(40);
    expect(out.children[1]?.height).toBe(20);
  });
});

describe("flex wrap", () => {
  const chips = (style: LayoutStyle): LayoutNode => ({
    style: { width: 100, flexDirection: "row", flexWrap: "wrap", gap: [5, 10], ...style },
    children: [0, 1, 2].map(() => ({ style: { width: 40, height: 20 } })),
  });
  const at = (out: ComputedLayout) => out.children.map((c) => [c.x, c.y] as const);

  test("items that do not fit on the line move to a new one, gaps between lines", () => {
    const out = computeLayout(
      { style: { flexDirection: "column", alignItems: "start" }, children: [chips({})] },
      200,
      200,
    );
    const wrap = out.children[0] as ComputedLayout;
    expect(at(wrap)).toEqual([
      [0, 0],
      [50, 0],
      [0, 25],
    ]);
    expect(wrap.height).toBe(45);
  });

  test("alignContent spreads the lines over the container's cross size", () => {
    const lines = (alignContent: LayoutStyle["alignContent"]) =>
      at(computeLayout(chips({ height: 100, alignContent }), 100, 100)).map(([, y]) => y);
    expect(lines("start")).toEqual([0, 0, 25]);
    expect(lines("center")).toEqual([27.5, 27.5, 52.5]);
    expect(lines("end")).toEqual([55, 55, 80]);
    expect(lines("space-between")).toEqual([0, 0, 80]);
    expect(lines("stretch")).toEqual([0, 0, 52.5]);
  });

  test("without wrap every item stays on one line and shrinks", () => {
    const out = computeLayout(chips({ height: 100, flexWrap: "nowrap" }), 100, 100);
    expect(out.children.map((c) => c.y)).toEqual([0, 0, 0]);
    expect(out.children[2]?.x).toBeCloseTo(200 / 3 + 20 / 3, 5);
  });
});

describe("layout cache", () => {
  test("a node laid out again under the same constraints is not measured again", () => {
    let calls = 0;
    const label: LayoutNode = {
      measure: (w, mode) => {
        calls++;
        return words("aa bbbb c")(w, mode);
      },
    };
    const panel: LayoutNode = { style: { flexDirection: "column" }, children: [label] };
    const first = computeLayout({ style: { flexDirection: "row" }, children: [panel] }, 200, 100);
    const measured = calls;
    expect(measured).toBeGreaterThan(0);
    // A new root around the same panel: the panel's subtree comes from the cache.
    const second = computeLayout(
      { style: { flexDirection: "row" }, children: [panel, { style: { width: 0 } }] },
      200,
      100,
    );
    expect(calls).toBe(measured);
    expect(second.children[0]).toBe(first.children[0]);
    // Other constraints lay it out afresh.
    const narrow = computeLayout({ style: { flexDirection: "row" }, children: [panel] }, 50, 100);
    expect(calls).toBeGreaterThan(measured);
    expect(narrow.children[0]?.children[0]?.height).toBe(30);
  });
});

describe("scroll containers", () => {
  const list = (style: LayoutStyle, children: LayoutNode[]): ComputedLayout =>
    computeLayout(
      {
        style: { width: 100, height: 50, padding: 5, flexDirection: "column", gap: 10, ...style },
        children,
      },
      100,
      50,
    );

  test("scrollWidth and scrollHeight reach the content's far edges plus the padding", () => {
    const out = list({}, [
      { style: { height: 40 } },
      { style: { height: 40, width: 130 } },
      { style: { position: "absolute", top: 120, left: 0, width: 10, height: 10 } },
    ]);
    expect(out.scrollHeight).toBe(135);
    expect(out.scrollWidth).toBe(140);
  });

  test("content smaller than the box scrolls nowhere: the scroll size is the box", () => {
    const out = list({}, [{ style: { height: 10 } }]);
    expect([out.scrollWidth, out.scrollHeight]).toEqual([100, 50]);
  });

  test("children of a scroll container keep their size along the scrolling axis and are clipped", () => {
    const out = list({ overflow: "scroll" }, [
      { style: { height: 40 } },
      { style: { height: 40 } },
    ]);
    expect(out.children.map((c) => c.height)).toEqual([40, 40]);
    expect(out.scrollHeight).toBe(100);
    expect(out.clipRect).toEqual({ x: 0, y: 0, width: 100, height: 50 });
    const across = list({ overflow: "scroll", scrollAxis: "x" }, [
      { style: { height: 40 } },
      { style: { height: 40 } },
    ]);
    expect(across.children.map((c) => c.height)).toEqual([15, 15]);
  });
});
