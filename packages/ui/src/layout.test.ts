import { describe, expect, test } from "vitest";
import { computeLayout, type LayoutNode } from "./layout.ts";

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
});
