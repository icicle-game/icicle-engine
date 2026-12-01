import { loadTextEngine, type TextEngine } from "@icicle-engine/text";
import { describe, expect, test } from "vitest";
import { UiInstanceList } from "./paint.ts";
import { GlyphAtlas } from "./text/glyph-atlas.ts";
import { UiSurface } from "./ui-surface.ts";
import { type UiColor, type UiNode, UiTree } from "./ui-tree.ts";

const rows = (count: number, height = 20): UiNode[] =>
  Array.from({ length: count }, (_, i) => ({ key: `row${i}`, style: { height } }));

/** A 100 x 50 list of five 20 px rows (scrolls 50 px) with a badge pinned at its top right. */
function listTree(extra: Partial<UiNode> = {}): UiTree {
  return new UiTree(
    {
      style: { flexDirection: "column", alignItems: "start" },
      children: [
        {
          key: "list",
          style: { width: 100, height: 50, flexDirection: "column", overflow: "scroll" },
          children: [
            ...rows(5),
            {
              key: "badge",
              style: { position: "absolute", top: 0, right: 0, width: 8, height: 8 },
            },
          ],
          ...extra,
        },
      ],
    },
    200,
    200,
  );
}

const wheel = (x: number, y: number, dy: number, modifiers = 0, dx = 0) =>
  ({ kind: "wheel", window: "main", x, y, dx, dy, modifiers }) as const;

describe("layout cache", () => {
  /** Counts the Text Engine's layouts; every text is 30 x 10. */
  const counting = () => {
    const engine = {
      calls: 0,
      layout: () => {
        engine.calls++;
        return {
          width: 30,
          height: 10,
          minContentWidth: 30,
          maxContentWidth: 30,
        } as ReturnType<TextEngine["layout"]>;
      },
    };
    return engine;
  };
  const label = (i: number): UiNode => ({
    key: i,
    text: { content: `Row ${i}`, style: { family: "ui", size: 10, lineHeight: 10 } },
  });

  test("scrolling lays out again without measuring any text", () => {
    const engine = counting();
    const tree = listTree({ children: Array.from({ length: 20 }, (_, i) => label(i)) });
    tree.layout(engine);
    const measured = engine.calls;
    tree.scrollTo("root/list", 0, 40);
    tree.layout(engine);
    expect(engine.calls).toBe(measured);
    expect(tree.findLayout("root/list/4")?.y).toBe(0);
  });

  test("a reused Build Boundary is not measured again when the tree around it rebuilds", () => {
    const engine = counting();
    let title = "a";
    const panel = (): UiNode => ({
      key: "panel",
      style: { flexDirection: "column" },
      children: [label(1), label(2)],
    });
    const tree = new UiTree(
      (ctx) => ({
        style: { flexDirection: "column" },
        children: [
          {
            key: "title",
            text: { content: title, style: { family: "ui", size: 10, lineHeight: 10 } },
          },
          ctx.memo("panel", [], panel),
        ],
      }),
      200,
      200,
    );
    tree.layout(engine);
    const measured = engine.calls;
    title = "b";
    tree.invalidate();
    tree.layout(engine);
    // Only the title is measured again.
    expect(engine.calls - measured).toBeLessThanOrEqual(measured / 3);
    expect(tree.findLayout("root/panel/2")).toBeDefined();
  });
});

describe("scroll containers", () => {
  test("the scroll position moves every child, absolute ones too", () => {
    const tree = listTree();
    tree.layout();
    tree.scrollTo("root/list", 0, 30);
    tree.layout();
    expect(tree.findLayout("root/list/row0")?.y).toBe(-30);
    expect(tree.findLayout("root/list/row2")?.y).toBe(10);
    expect(tree.findLayout("root/list/badge")?.y).toBe(-30);
    expect(tree.findLayout("root/list")?.y).toBe(0);
  });

  test("the position stays within the content: no overscroll past either end", () => {
    const tree = listTree();
    tree.layout();
    tree.scrollTo("root/list", 0, 1000);
    expect(tree.scrollPosition("root/list")).toEqual([0, 50]);
    tree.scrollTo("root/list", 0, -5);
    expect(tree.scrollPosition("root/list")).toEqual([0, 0]);
  });

  test("a list whose content shrinks is pulled back inside it", () => {
    const tree = listTree();
    tree.layout();
    tree.scrollTo("root/list", 0, 50);
    tree.root = {
      style: { flexDirection: "column", alignItems: "start" },
      children: [
        {
          key: "list",
          style: { width: 100, height: 50, flexDirection: "column", overflow: "scroll" },
          children: rows(3),
        },
      ],
    };
    tree.layout();
    expect(tree.findLayout("root/list/row0")?.y).toBe(-10);
  });

  test("children of a scroll container are clipped to it", () => {
    const tree = listTree();
    tree.layout();
    expect(tree.findLayout("root/list/row4")?.clipRect).toEqual({
      x: 0,
      y: 0,
      width: 100,
      height: 50,
    });
  });

  test("a mouse wheel tick scrolls three rows, smoothly: 95% of the way after 120 ms", () => {
    const tree = listTree({ children: rows(50) });
    tree.wheelStep = 60;
    tree.time = 1000;
    tree.layout();
    new UiSurface(tree).dispatch(wheel(10, 10, -1));
    expect(tree.scrollPosition("root/list")[1]).toBe(0);
    tree.time = 1120;
    expect(tree.scrollPosition("root/list")[1]).toBeCloseTo(57, 0);
    tree.time = 2000;
    expect(tree.scrollPosition("root/list")[1]).toBeCloseTo(60, 3);
  });

  test("the smoothed position at a moment does not depend on how many frames ran", () => {
    const run = (fps: number) => {
      const tree = listTree({ children: rows(50) });
      tree.time = 0;
      tree.layout();
      new UiSurface(tree).dispatch(wheel(10, 10, -1));
      for (let t = 0; t <= 100; t += 1000 / fps) {
        tree.time = t;
        tree.layout();
      }
      tree.time = 100;
      return tree.scrollPosition("root/list")[1];
    };
    expect(run(60)).toBe(run(144));
  });

  test("trackpad fractions scroll at once; reduced motion makes wheel ticks immediate too", () => {
    const tree = listTree({ children: rows(50) });
    tree.wheelStep = 60;
    tree.time = 0;
    tree.layout();
    const surface = new UiSurface(tree);
    surface.dispatch(wheel(10, 10, -0.5));
    expect(tree.scrollPosition("root/list")[1]).toBe(30);
    tree.scrollT95 = 0;
    surface.dispatch(wheel(10, 10, -1));
    expect(tree.scrollPosition("root/list")[1]).toBe(90);
  });

  test("the wheel goes to the nearest scroll container that can still move that way", () => {
    const tree = new UiTree(
      {
        style: { flexDirection: "column", alignItems: "start" },
        children: [
          {
            key: "outer",
            style: { width: 100, height: 50, flexDirection: "column", overflow: "scroll" },
            children: [
              {
                key: "inner",
                style: { width: 100, height: 30, flexDirection: "column", overflow: "scroll" },
                children: rows(2),
              },
              ...rows(5),
            ],
          },
        ],
      },
      200,
      200,
    );
    tree.scrollT95 = 0;
    tree.wheelStep = 6;
    tree.layout();
    const surface = new UiSurface(tree);
    surface.dispatch(wheel(10, 10, -1));
    expect(tree.scrollPosition("root/outer/inner")).toEqual([0, 6]);
    tree.scrollTo("root/outer/inner", 0, 10);
    tree.layout();
    surface.dispatch(wheel(10, 10, -1));
    expect(tree.scrollPosition("root/outer/inner")).toEqual([0, 10]);
    expect(tree.scrollPosition("root/outer")).toEqual([0, 6]);
  });

  test("Shift turns the wheel sideways; Ctrl leaves scrolling to onWheel", () => {
    const zooms: number[] = [];
    const tree = new UiTree(
      {
        style: { flexDirection: "column", alignItems: "start" },
        onWheel: (e) => zooms.push(e.dy),
        children: [
          {
            key: "strip",
            style: { width: 50, height: 20, overflow: "scroll", scrollAxis: "x" },
            children: rows(5).map((r) => ({ ...r, style: { width: 30, height: 20 } })),
          },
        ],
      },
      200,
      200,
    );
    tree.scrollT95 = 0;
    tree.wheelStep = 6;
    tree.layout();
    const surface = new UiSurface(tree);
    surface.dispatch(wheel(10, 10, -1, 1));
    expect(tree.scrollPosition("root/strip")).toEqual([6, 0]);
    surface.dispatch(wheel(10, 10, -1, 2));
    expect(tree.scrollPosition("root/strip")).toEqual([6, 0]);
    expect(zooms).toEqual([-1]);
  });

  test("scrollIntoView brings a row to the nearest edge or the centre", () => {
    const tree = listTree({ children: rows(50) });
    tree.layout();
    tree.scrollIntoView("root/list/row10", "nearest");
    expect(tree.scrollPosition("root/list")).toEqual([0, 170]);
    tree.layout();
    tree.scrollIntoView("root/list/row2", "nearest");
    expect(tree.scrollPosition("root/list")).toEqual([0, 40]);
    tree.layout();
    tree.scrollIntoView("root/list/row20", "center");
    expect(tree.scrollPosition("root/list")).toEqual([0, 385]);
  });

  test("scrollIntoView brings a row taller than the list to its start", () => {
    const tree = listTree({ children: [...rows(1), { key: "tall", style: { height: 200 } }] });
    tree.layout();
    tree.scrollIntoView("root/list/tall");
    expect(tree.scrollPosition("root/list")).toEqual([0, 20]);
    tree.layout();
    tree.scrollIntoView("root/list/tall");
    expect(tree.scrollPosition("root/list")).toEqual([0, 20]);
  });

  test("Tab brings what it focuses into view", () => {
    const tree = listTree({ children: rows(10).map((r) => ({ ...r, focusable: true })) });
    tree.layout();
    const surface = new UiSurface(tree);
    for (let i = 0; i < 4; i++) {
      surface.dispatch({
        ...{ kind: "key", window: "main", phase: "down", code: "Tab", key: "Tab" },
        ...{ repeat: false, modifiers: 0 },
      });
      tree.layout();
    }
    expect(tree.scrollPosition("root/list")).toEqual([0, 30]);
  });
});

const textEngine = await loadTextEngine();

describe("scrollbars", () => {
  const THUMB: UiColor = [0, 1, 0, 0.5];
  const atlas = new GlyphAtlas(textEngine);
  /** A 100 x 50 list of ten rows: 200 px of content, 150 px of scrolling. */
  const scrolled = () => {
    const tree = listTree({ children: rows(10) });
    tree.root = {
      ...tree.root,
      children: [
        {
          ...(tree.root.children?.[0] as UiNode),
          style: { ...tree.root.children?.[0]?.style, scrollbarColor: THUMB },
        },
      ],
    };
    return tree;
  };
  /** The thumb's device rect and color painted at `time` ms, or undefined when none is. */
  const thumb = (tree: UiTree, time: number, surface?: UiSurface) => {
    const list = new UiInstanceList();
    tree.paint(list, {
      width: 200,
      height: 200,
      scale: 1,
      atlas,
      time: time / 1000,
      ...(surface ? { surface } : {}),
    });
    for (let i = 0; i < list.count; i++) {
      const f = list.instances.subarray(i * 32, i * 32 + 12);
      if (f[8] === 0 && f[9] === 1 && f[10] === 0) {
        return { rect: [f[0], f[1], f[2], f[3]], alpha: f[11] as number };
      }
    }
    return undefined;
  };
  const pointer = (phase: "move" | "down" | "up" | "cancel", x: number, y: number, buttons = 0) =>
    ({
      kind: "pointer",
      window: "main",
      phase,
      pointerId: 0,
      x,
      y,
      button: 0,
      buttons: phase === "down" ? 1 : buttons,
      modifiers: 0,
    }) as const;

  test("a scrolled list paints a 4 px thumb at its right edge, sized and placed by the position", () => {
    const tree = scrolled();
    thumb(tree, 0);
    tree.scrollTo("root/list", 0, 75);
    // Track: 2 px in from each end, 46 px; thumb 46 * 50 / 200 kept at least 20 px.
    expect(thumb(tree, 0)).toEqual({ rect: [94, 15, 4, 20], alpha: 0.5 });
  });

  test("the scrollbar fades out a second after scrolling and shows while the pointer is over the list", () => {
    const tree = scrolled();
    thumb(tree, 0);
    tree.scrollTo("root/list", 0, 75);
    expect(thumb(tree, 1000)?.alpha).toBe(0.5);
    expect(thumb(tree, 1050)?.alpha).toBeCloseTo(0.25, 5);
    expect(thumb(tree, 1100)).toBeUndefined();
    const surface = new UiSurface(tree);
    surface.dispatch(pointer("move", 20, 20));
    expect(thumb(tree, 5000, surface)?.alpha).toBe(0.5);
    surface.dispatch(pointer("cancel", 20, 20));
    expect(thumb(tree, 7000, surface)).toBeUndefined();
  });

  test("a list that does not overflow has no scrollbar", () => {
    const tree = listTree({
      children: rows(2),
      style: { width: 100, height: 50, overflow: "scroll", scrollbarColor: THUMB },
    });
    const surface = new UiSurface(tree);
    tree.layout();
    surface.dispatch(pointer("move", 20, 20));
    expect(thumb(tree, 5000, surface)).toBeUndefined();
  });

  test("hovering the bar widens the thumb to 6 px", () => {
    const tree = scrolled();
    thumb(tree, 0);
    const surface = new UiSurface(tree);
    surface.dispatch(pointer("move", 97, 20));
    expect(thumb(tree, 5000, surface)?.rect).toEqual([93, 2, 6, 20]);
  });

  test("dragging the thumb scrolls by the content-to-track ratio; pressing the track pages", () => {
    const tree = scrolled();
    tree.scrollT95 = 0;
    thumb(tree, 0);
    tree.scrollTo("root/list", 0, 75);
    thumb(tree, 0);
    const surface = new UiSurface(tree);
    surface.dispatch(pointer("down", 96, 25));
    surface.dispatch(pointer("move", 96, 38, 1));
    // 13 px of 26 px of thumb travel is half of the 150 px range.
    expect(tree.scrollPosition("root/list")).toEqual([0, 150]);
    surface.dispatch(pointer("up", 96, 38));
    tree.layout();
    surface.dispatch(pointer("down", 96, 5));
    surface.dispatch(pointer("up", 96, 5));
    expect(tree.scrollPosition("root/list")).toEqual([0, 100]);
  });
});
