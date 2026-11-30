import { loadTextEngine, type TextEngine } from "@icicle-engine/text";
import { describe, expect, test } from "vitest";
import { icon, iconCodePoint } from "./icons/icon.ts";
import { UiInteractionController } from "./interaction.ts";
import { UiInstanceList } from "./paint.ts";
import { GlyphAtlas } from "./text/glyph-atlas.ts";
import {
  placePortal,
  type UiBuildContext,
  type UiColor,
  type UiNode,
  type UiPlacement,
  UiTree,
} from "./ui-tree.ts";

const box = (
  key: string | number,
  children: UiNode[] = [],
  style: UiNode["style"] = {},
): UiNode => ({
  key,
  style: { width: 10, height: 10, ...style },
  children,
});

describe("keyed ids", () => {
  test("a node's id is its parent's id, a slash and its key, or its index when unkeyed", () => {
    const tree = new UiTree(
      { key: "root", children: [box("dock", [box("row:7f3a"), { style: {} }]), { style: {} }] },
      100,
      100,
    );
    const ids = tree.layout().map((e) => e.id);
    expect(ids).toEqual(["root", "root/dock", "root/dock/row:7f3a", "root/dock/1", "root/1"]);
    expect(tree.findLayout("root/dock/row:7f3a")?.key).toBe("row:7f3a");
  });

  test("an unkeyed root is called root", () => {
    expect(new UiTree({}, 10, 10).layout()[0]?.id).toBe("root");
  });

  test("two siblings with the same key throw", () => {
    const tree = new UiTree({ key: "root", children: [box("a"), box("b"), box("a")] }, 100, 100);
    expect(() => tree.layout()).toThrow(/"a".*"root"/);
  });

  test("findKey finds the first node in paint order whose own key matches", () => {
    const tree = new UiTree({ children: [box("p", [box("x")]), box("x")] }, 100, 100);
    tree.layout();
    expect(tree.findKey("x")?.id).toBe("root/p/x");
    expect(tree.findKey("missing")).toBeUndefined();
  });
});

describe("text", () => {
  test("a text node measures through the Text Engine in the tree's locale", () => {
    const seen: (string | undefined)[] = [];
    const engine: Pick<TextEngine, "layout"> = {
      layout: (_content, style, options = {}) => {
        seen.push(style.lang);
        const max = options.maxWidth;
        return {
          width: Math.min(max ?? 50, 50),
          height: max !== undefined && max < 50 ? 32 : 16,
          minContentWidth: 20,
          maxContentWidth: 50,
        } as ReturnType<TextEngine["layout"]>;
      },
    };
    const label: UiNode = {
      key: "label",
      text: { content: "Hello world", style: { family: "ui", size: 12, lineHeight: 16 } },
    };
    const tree = new UiTree(
      { style: { flexDirection: "column", alignItems: "start" }, children: [label] },
      100,
      100,
    );
    tree.locale = "zh-CN";
    tree.layout(engine);
    expect([tree.findKey("label")?.width, tree.findKey("label")?.height]).toEqual([50, 16]);
    expect(seen).toContain("zh-CN");
  });
});

describe("Build Boundaries", () => {
  test("a boundary returns last build's subtree while its deps are unchanged", () => {
    let version = 1;
    let builds = 0;
    let frame = 0;
    const panel = (ctx: UiBuildContext) =>
      ctx.memo("panel:hierarchy", [version], () => {
        builds++;
        return box("hierarchy", [box(`v${version}`)]);
      });
    const tree = new UiTree((ctx) => ({ children: [panel(ctx), box(`frame${frame++}`)] }));
    tree.build();
    const first = tree.root.children?.[0];
    tree.invalidate();
    tree.build();
    expect(tree.root.children?.[0]).toBe(first);
    expect(builds).toBe(1);

    version = 2;
    tree.invalidate();
    tree.build();
    expect(tree.root.children?.[0]).not.toBe(first);
    expect(tree.root.children?.[0]?.children?.[0]?.key).toBe("v2");
    expect(builds).toBe(2);
  });

  test("the build only reruns after invalidate", () => {
    let builds = 0;
    const tree = new UiTree(() => {
      builds++;
      return {};
    });
    expect(tree.build()).toBe(true);
    expect(tree.build()).toBe(false);
    tree.invalidate();
    expect(tree.build()).toBe(true);
    expect(builds).toBe(2);
  });

  test("boundaries inside a reused boundary survive until it rebuilds", () => {
    let outer = 1;
    let inner = 1;
    let innerBuilds = 0;
    const tree = new UiTree((ctx) =>
      ctx.memo("outer", [outer], () => ({
        children: [
          ctx.memo("inner", [inner], () => {
            innerBuilds++;
            return box("inner");
          }),
        ],
      })),
    );
    tree.build();
    tree.invalidate();
    tree.build(); // outer reused: inner is not called but must stay cached
    outer = 2;
    tree.invalidate();
    tree.build(); // outer rebuilds, inner deps unchanged: reuse
    expect(innerBuilds).toBe(1);
    inner = 2;
    outer = 3;
    tree.invalidate();
    tree.build();
    expect(innerBuilds).toBe(2);
  });

  test("using a boundary key twice in one build throws", () => {
    const tree = new UiTree((ctx) => ({
      children: [ctx.memo("same", [], () => box("a")), ctx.memo("same", [], () => box("b"))],
    }));
    expect(() => tree.build()).toThrow(/"same"/);
  });
});

describe("UiStateStore", () => {
  test("state stays with an id across rebuilds and goes once the id misses two trees", () => {
    const tree = new UiTree({ children: [box("list")] }, 100, 100);
    tree.layout();
    tree.state.set("root/list", "scroll", 120);
    tree.root = { children: [box("list"), box("other")] };
    tree.layout();
    expect(tree.state.get("root/list", "scroll")).toBe(120);

    tree.root = { children: [box("other")] };
    tree.layout();
    expect(tree.state.get("root/list", "scroll")).toBe(120);
    tree.layout();
    expect(tree.state.get("root/list", "scroll")).toBeUndefined();
  });

  test("a retained id keeps its state while out of the tree", () => {
    const tree = new UiTree({ children: [box("menu")] }, 100, 100);
    tree.layout();
    tree.state.set("root/menu", "opacity", 0.5);
    tree.state.retain("root/menu");
    tree.root = {};
    tree.layout();
    tree.layout();
    expect(tree.state.get("root/menu", "opacity")).toBe(0.5);
    tree.state.release("root/menu");
    tree.layout();
    tree.layout();
    expect(tree.state.get("root/menu", "opacity")).toBeUndefined();
  });
});

const overlay = (key: string, children: UiNode[] = [], style: UiNode["style"] = {}): UiNode => ({
  key,
  portal: { layer: "overlay" },
  style: { left: 0, top: 0, width: 20, height: 20, ...style },
  children,
});

describe("Portals and UI Layers", () => {
  test("a Portal leaves its parent's layout and paints after the base tree", () => {
    const tree = new UiTree(
      { style: { flexDirection: "column" }, children: [box("a", [overlay("menu")]), box("b")] },
      100,
      100,
    );
    const order = tree.layout().map((e) => e.id);
    expect(order).toEqual(["root", "root/a", "root/b", "root/a/menu"]);
    // "b" sits right under "a": the Portal took no room in the column.
    expect(tree.findLayout("root/b")?.y).toBe(10);
    expect(tree.findLayout("root/a/menu")?.layer).toBe("overlay");
    expect(tree.findLayout("root/a/menu")?.parent).toBeNull();
  });

  test("layers paint base, overlay, toast, tooltip, drag whatever the tree order", () => {
    const portal = (key: string, layer: "overlay" | "toast" | "tooltip" | "drag"): UiNode => ({
      key,
      portal: { layer },
      style: { width: 5, height: 5 },
    });
    const tree = new UiTree(
      {
        children: [
          portal("drag", "drag"),
          portal("tip", "tooltip"),
          portal("toast", "toast"),
          portal("menu", "overlay"),
          box("panel"),
        ],
      },
      100,
      100,
    );
    expect(tree.layout().map((e) => e.key)).toEqual([
      "root",
      "panel",
      "menu",
      "toast",
      "tip",
      "drag",
    ]);
  });

  test("within a layer a Portal opened later paints above, even when it comes first in the tree", () => {
    const modal = overlay("modal", [box("body")]);
    const tree = new UiTree({ children: [box("header"), modal] }, 100, 100);
    tree.layout();
    // A dropdown opens in the header (earlier in tree order) while the modal is open.
    tree.root = { children: [box("header", [overlay("dropdown")]), modal] };
    const keys = tree.layout().map((e) => e.key);
    expect(keys.indexOf("dropdown")).toBeGreaterThan(keys.indexOf("body"));
    // Closing and reopening the modal puts it back on top.
    tree.root = { children: [box("header", [overlay("dropdown")])] };
    tree.layout();
    tree.root = { children: [box("header", [overlay("dropdown")]), modal] };
    const reopened = tree.layout().map((e) => e.key);
    expect(reopened.indexOf("modal")).toBeGreaterThan(reopened.indexOf("dropdown"));
  });

  test("a Portal whose owner is hidden is not shown", () => {
    const tree = new UiTree(
      { children: [{ key: "owner", visible: false, children: [overlay("menu")] }] },
      100,
      100,
    );
    expect(tree.layout().map((e) => e.key)).toEqual(["root"]);
  });

  test("a Portal inside a Portal opened in the same frame paints above it", () => {
    const tree = new UiTree({ children: [overlay("menu", [overlay("submenu")])] }, 100, 100);
    expect(tree.layout().map((e) => e.key)).toEqual(["root", "menu", "submenu"]);
  });

  test("a Portal is not clipped by its owner and is placed in window coordinates", () => {
    const tree = new UiTree(
      {
        children: [
          box("island", [overlay("menu", [], { left: 70, top: 60 })], {
            margin: [30, 0, 0, 30],
            overflow: "clip",
          }),
        ],
      },
      100,
      100,
    );
    tree.layout();
    const menu = tree.findLayout("root/island/menu");
    expect([menu?.x, menu?.y, menu?.clipRect]).toEqual([70, 60, null]);
  });

  test("an anchored Portal sits under its anchor at max-content size", () => {
    const tree = new UiTree(
      {
        children: [
          box("button", [], { margin: [10, 0, 0, 20], width: 40, height: 16 }),
          {
            key: "menu",
            portal: { layer: "overlay", anchor: { to: "root/button", placement: "bottom-start" } },
            children: [box("item", [], { width: 30, height: 12 })],
          },
        ],
      },
      200,
      200,
    );
    tree.layout();
    const menu = tree.findLayout("root/menu");
    expect([menu?.x, menu?.y, menu?.width, menu?.height]).toEqual([20, 30, 30, 12]);
  });

  test("matchAnchorWidth makes a dropdown as wide as its field", () => {
    const tree = new UiTree(
      {
        children: [
          box("field", [], { width: 90, height: 20 }),
          {
            key: "list",
            portal: {
              layer: "overlay",
              anchor: { to: "root/field", placement: "bottom-start", matchAnchorWidth: true },
            },
            children: [box("item", [], { width: 30, height: 12 })],
          },
        ],
      },
      200,
      200,
    );
    tree.layout();
    expect(tree.findLayout("root/list")?.width).toBe(90);
  });

  test("placement flips to the side that fits, then shifts to stay inside the window", () => {
    const anchor = { x: 180, y: 180, width: 10, height: 10 };
    // Below does not fit in a 200 x 200 window; above does.
    expect(placePortal(anchor, 40, 50, 200, 200, "bottom-start")).toEqual([152, 126]);
    expect(placePortal(anchor, 40, 50, 200, 200, "bottom-start", { flip: false })).toEqual([
      152, 142,
    ]);
    // Centered under a point near the left edge, shifted to keep 8 from it.
    const point = { x: 2, y: 20, width: 0, height: 0 };
    expect(placePortal(point, 40, 10, 200, 200, "bottom")).toEqual([8, 24]);
    const square = { x: 50, y: 50, width: 20, height: 20 };
    expect(placePortal(square, 30, 30, 200, 200, "right")).toEqual([74, 45]);
  });

  test("a Portal whose anchor is gone is dismissed once and not laid out", () => {
    let dismissed = 0;
    const menu: UiNode = {
      key: "menu",
      portal: {
        layer: "overlay",
        anchor: { to: "root/gone", placement: "bottom" },
        onDismiss: () => dismissed++,
      },
    };
    const tree = new UiTree({ children: [menu] }, 100, 100);
    tree.layout();
    tree.layout();
    expect(dismissed).toBe(1);
    expect(tree.findLayout("root/menu")).toBeUndefined();
  });

  test("layers below an open modal Portal get no hits", () => {
    const button: UiNode = { key: "under", role: "button", style: { width: 50, height: 50 } };
    const modal: UiNode = {
      key: "modal",
      portal: { layer: "overlay", modal: true },
      style: { left: 60, top: 60, width: 10, height: 10 },
    };
    const tree = new UiTree({ children: [button, modal] }, 100, 100);
    tree.layout();
    expect(tree.hitTest(10, 10)).toBeUndefined();
    tree.root = { children: [button] };
    tree.layout();
    expect(tree.hitTest(10, 10)?.id).toBe("root/under");
  });
});

describe("hit testing", () => {
  const button = (
    key: string,
    style: UiNode["style"] = {},
    extra: Partial<UiNode> = {},
  ): UiNode => ({
    key,
    role: "button",
    style: { position: "absolute", left: 0, top: 0, width: 40, height: 40, ...style },
    ...extra,
  });

  test("a point outside a rounded corner misses, one inside the curve hits", () => {
    const tree = new UiTree({ children: [button("b", { radius: 20 })] }, 100, 100);
    tree.layout();
    expect(tree.hitTest(2, 2)).toBeUndefined();
    expect(tree.hitTest(20, 2)?.id).toBe("root/b");
    expect(tree.hitTest(7, 7)?.id).toBe("root/b");
  });

  test("hitSlop grows the hit area past the box on every side", () => {
    const splitter = button("split", { left: 40, width: 4, height: 100 }, { hitSlop: 2 });
    const tree = new UiTree({ children: [splitter] }, 100, 100);
    tree.layout();
    expect(tree.hitTest(38.5, 50)?.id).toBe("root/split");
    expect(tree.hitTest(45.5, 50)?.id).toBe("root/split");
    expect(tree.hitTest(37, 50)).toBeUndefined();
  });

  test("pointerEvents none lets the pointer through the node and its subtree", () => {
    const over: UiNode = {
      key: "over",
      pointerEvents: "none",
      style: { position: "absolute", left: 0, top: 0, width: 40, height: 40 },
      children: [button("inner")],
    };
    const tree = new UiTree({ children: [button("under"), over] }, 100, 100);
    tree.layout();
    expect(tree.hitTest(10, 10)?.id).toBe("root/under");
    expect(tree.pick(10, 10)?.id).toBe("root/under");
  });

  test("a child outside its clipping ancestor's rounded corner is not hit", () => {
    const island: UiNode = {
      key: "island",
      style: { width: 40, height: 40, overflow: "clip", radius: 20 },
      children: [button("fill")],
    };
    const tree = new UiTree({ children: [island] }, 100, 100);
    tree.layout();
    expect(tree.hitTest(2, 2)).toBeUndefined();
    expect(tree.hitTest(20, 20)?.id).toBe("root/island/fill");
  });

  test("a Portal fading out, and everything in it, is not hit", () => {
    let open = true;
    const tree = new UiTree((ctx) => ({
      children: [
        button("under"),
        ...(ctx.presence("root/menu", open).mounted
          ? [
              {
                key: "menu",
                portal: { layer: "overlay" as const },
                presence: "fade" as const,
                style: { left: 0, top: 0, width: 40, height: 40 },
                children: [button("item")],
              },
            ]
          : []),
      ],
    }));
    tree.layout();
    expect(tree.hitTest(10, 10)?.id).toBe("root/menu/item");
    open = false;
    tree.invalidate();
    tree.layout();
    expect(tree.findNode("root/menu/item")).toBeDefined();
    expect(tree.hitTest(10, 10)?.id).toBe("root/under");
  });

  test("pick finds the top-most node that paints or handles input; empty layout boxes let it through", () => {
    const label: UiNode = {
      key: "label",
      text: { content: "Hi", style: { family: "ui", size: 10, lineHeight: 12 } },
      style: { position: "absolute", left: 0, top: 0, width: 40, height: 40 },
    };
    const frame: UiNode = {
      key: "frame",
      style: { position: "absolute", width: 100, height: 100 },
    };
    const tree = new UiTree({ children: [button("b"), label, frame] }, 100, 100);
    tree.layout();
    expect(tree.pick(10, 10)?.id).toBe("root/label");
    expect(tree.hitTest(10, 10)?.id).toBe("root/b");
    expect(tree.pick(80, 80)).toBeUndefined();
  });
});

const FLOATS = 32;
/** Fill colors of the instances in paint order. */
function fills(list: UiInstanceList): UiColor[] {
  const out: UiColor[] = [];
  const f = list.instances;
  for (let i = 0; i < list.count; i++) {
    const c = f.subarray(i * FLOATS + 8, i * FLOATS + 12);
    out.push([c[0] ?? 0, c[1] ?? 0, c[2] ?? 0, c[3] ?? 0]);
  }
  return out;
}

const engine = await loadTextEngine();
const RED: UiColor = [1, 0, 0, 1];
const BLUE: UiColor = [0, 0, 1, 1];
const GREEN: UiColor = [0, 1, 0, 1];

describe("paint", () => {
  const atlas = new GlyphAtlas(engine);
  const target = (controller?: UiInteractionController) => ({
    width: 100,
    height: 100,
    scale: 1,
    atlas,
    ...(controller ? { controller } : {}),
  });
  const pointer = (phase: "move" | "down", x: number, y: number) =>
    ({
      kind: "pointer",
      window: "main",
      phase,
      pointerId: 0,
      x,
      y,
      button: 0,
      buttons: phase === "down" ? 1 : 0,
      modifiers: 0,
    }) as const;

  test("hover and press variants resolve at paint time without a rebuild", () => {
    let builds = 0;
    const tree = new UiTree(() => {
      builds++;
      return {
        children: [
          {
            key: "btn",
            role: "button",
            onClick: () => {},
            style: { width: 40, height: 40, background: RED },
            variants: { hover: { background: BLUE }, press: { background: GREEN } },
          },
        ],
      };
    });
    const ctrl = new UiInteractionController();
    const list = new UiInstanceList();
    tree.paint(list, target(ctrl));
    expect(fills(list)).toEqual([RED]);
    ctrl.dispatchEvent(tree, pointer("move", 10, 10));
    expect(tree.paint(list, target(ctrl)).changed).toBe(true);
    expect(fills(list)).toEqual([BLUE]);
    ctrl.dispatchEvent(tree, pointer("down", 10, 10));
    tree.paint(list, target(ctrl));
    expect(fills(list)).toEqual([GREEN]);
    expect(builds).toBe(1);
  });

  test("a hover variant paints on every node of the hover path, not only the one under the pointer", () => {
    const tree = new UiTree({
      children: [
        {
          key: "row",
          style: { width: 80, height: 40, background: RED },
          variants: { hover: { background: BLUE } },
          children: [
            { key: "btn", role: "button", style: { width: 20, height: 20, background: GREEN } },
          ],
        },
      ],
    });
    const ctrl = new UiInteractionController();
    const list = new UiInstanceList();
    tree.paint(list, target(ctrl));
    ctrl.dispatchEvent(tree, pointer("move", 5, 5));
    tree.paint(list, target(ctrl));
    expect(fills(list)).toEqual([BLUE, GREEN]);
  });

  test("the focusVisible variant paints after a keyboard focus move, not after a press", () => {
    const tree = new UiTree({
      children: [
        {
          key: "btn",
          role: "button",
          style: { width: 40, height: 40, background: RED },
          variants: { focusVisible: { background: BLUE } },
        },
      ],
    });
    const ctrl = new UiInteractionController();
    const list = new UiInstanceList();
    tree.paint(list, target(ctrl));
    ctrl.dispatchEvent(tree, pointer("down", 10, 10));
    tree.paint(list, target(ctrl));
    expect(fills(list)).toEqual([RED]);
    ctrl.focus(tree, null);
    ctrl.dispatchEvent(tree, {
      kind: "key",
      window: "main",
      phase: "down",
      code: "Tab",
      key: "Tab",
      repeat: false,
      modifiers: 0,
    });
    tree.paint(list, target(ctrl));
    expect(fills(list)).toEqual([BLUE]);
  });

  test("the dropTarget variant paints on the node a drag would drop on", () => {
    const tree = new UiTree({
      children: [
        {
          key: "src",
          role: "listitem",
          style: { width: 20, height: 20 },
          drag: { payload: () => ({ kind: "k", data: null, label: "" }) },
        },
        {
          key: "dst",
          style: { width: 40, height: 40, background: RED },
          variants: { dropTarget: { background: BLUE } },
          drop: { accept: () => "move", onDrop: () => {} },
        },
      ],
    });
    const ctrl = new UiInteractionController();
    const list = new UiInstanceList();
    tree.paint(list, target(ctrl));
    ctrl.dispatchEvent(tree, pointer("down", 5, 5));
    ctrl.dispatchEvent(tree, { ...pointer("move", 30, 10), buttons: 1 });
    tree.paint(list, target(ctrl));
    expect(fills(list)).toContainEqual(BLUE);
  });

  test("a frame where nothing changed leaves the list as it was", () => {
    const tree = new UiTree({ style: { background: RED } });
    const list = new UiInstanceList();
    expect(tree.paint(list, target()).changed).toBe(true);
    expect(tree.paint(list, target()).changed).toBe(false);
    expect(fills(list)).toEqual([RED]);
    tree.root = { style: { background: BLUE } };
    expect(tree.paint(list, target()).changed).toBe(true);
    expect(fills(list)).toEqual([BLUE]);
  });

  test("a frame lays out and repaints again once a fallback font joined the Text Engine", () => {
    let revision = 0;
    const grown = Object.create(engine, { revision: { get: () => revision } });
    const at = { ...target(), atlas: new GlyphAtlas(grown) };
    const tree = new UiTree({
      text: { content: "░", style: { family: "ui", size: 12, lineHeight: 16 } },
    });
    const list = new UiInstanceList();
    tree.paint(list, at);
    expect(tree.paint(list, at).changed).toBe(false);
    revision++;
    expect(tree.paint(list, at).changed).toBe(true);
  });

  test("a frame repaints when a shown Window Texture was replaced", () => {
    let shown = { width: 10, height: 10 } as GPUTexture;
    const images = { resolve: () => shown };
    const tree = new UiTree({
      image: { source: { windowTexture: { app: "game", window: "main" } } },
      style: { width: 10, height: 10 },
    });
    const list = new UiInstanceList();
    tree.paint(list, { ...target(), images });
    expect(tree.paint(list, { ...target(), images }).changed).toBe(false);
    shown = { width: 20, height: 20 } as GPUTexture;
    expect(tree.paint(list, { ...target(), images }).changed).toBe(true);
    expect(list.batches.at(-1)?.texture).toBe(shown);
  });

  test("hovering a node damps its fill through in-between colors, then the tree goes idle", () => {
    const tree = new UiTree({
      children: [
        {
          key: "btn",
          role: "button",
          onClick: () => {},
          style: { width: 40, height: 40, background: RED },
          variants: { hover: { background: BLUE } },
        },
      ],
    });
    const ctrl = new UiInteractionController();
    const list = new UiInstanceList();
    let time = 0;
    const frame = () => {
      time += 1 / 60;
      return tree.paint(list, { ...target(ctrl), time });
    };
    frame();
    ctrl.dispatchEvent(tree, pointer("move", 10, 10));
    frame();
    expect(fills(list)).toEqual([RED]);
    expect(tree.motion.active).toBe(true);
    frame();
    const [r = 0, , b = 0] = fills(list)[0] ?? [];
    expect(r).toBeGreaterThan(0.05);
    expect(r).toBeLessThan(0.95);
    expect(b).toBeGreaterThan(0.05);
    expect(b).toBeLessThan(0.95);
    let frames = 0;
    while (tree.motion.active && frames++ < 60) expect(frame().changed).toBe(true);
    expect(fills(list)).toEqual([BLUE]);
    expect(frames).toBeLessThan(30);
    expect(frame().changed).toBe(false);
  });

  test("hovered text damps from the color it inherits, never through transparent", () => {
    const tree = new UiTree({
      style: { color: RED },
      children: [
        {
          key: "btn",
          role: "button",
          text: { content: "W", style: { family: "ui", size: 12, lineHeight: 16 } },
          variants: { hover: { color: BLUE } },
        },
      ],
    });
    const ctrl = new UiInteractionController();
    const list = new UiInstanceList();
    let time = 0;
    const frame = () => {
      time += 1 / 60;
      tree.paint(list, { ...target(ctrl), time });
      return fills(list).at(-1) ?? [];
    };
    expect(frame()).toEqual(RED);
    ctrl.dispatchEvent(tree, pointer("move", 2, 2));
    frame();
    const [r = 0, , b = 0, a = 0] = frame();
    expect(a).toBe(1);
    expect(r).toBeGreaterThan(0.05);
    expect(b).toBeGreaterThan(0.05);
  });

  test("a node with transition none, or not interactive, changes color at once", () => {
    const node = (color: UiColor, transition?: "none"): UiNode => ({
      key: "btn",
      role: "button",
      ...(transition ? { transition } : {}),
      style: { width: 40, height: 40, background: color },
    });
    for (const [before, after] of [
      [node(RED, "none"), node(BLUE, "none")],
      [box("panel", [], { background: RED }), box("panel", [], { background: BLUE })],
    ] as const) {
      const tree = new UiTree({ children: [before] });
      const list = new UiInstanceList();
      tree.paint(list, { ...target(), time: 0 });
      tree.root = { children: [after] };
      tree.paint(list, { ...target(), time: 1 / 60 });
      tree.paint(list, { ...target(), time: 2 / 60 });
      expect(fills(list)).toEqual([BLUE]);
    }
  });

  test("a layout transition springs the painted box from its old place to its new one", () => {
    const at = (left: number): UiNode => ({
      children: [
        {
          key: "bar",
          layoutTransition: true,
          style: { position: "absolute", left, top: 0, width: 10, height: 2, background: RED },
          children: [box("dot", [], { background: BLUE })],
        },
      ],
    });
    const tree = new UiTree(at(0));
    const list = new UiInstanceList();
    let time = 0;
    const frame = () => {
      time += 1 / 60;
      return tree.paint(list, { ...target(), time });
    };
    const xs = () => [0, 1].map((i) => list.instances[i * FLOATS] ?? Number.NaN);
    frame();
    tree.root = at(50);
    frame();
    frame();
    const [bar = 0, dot = 0] = xs();
    expect(bar).toBeGreaterThan(0);
    expect(bar).toBeLessThan(50);
    // The subtree rides along.
    expect(dot).toBe(bar);
    for (let i = 0; i < 120 && tree.motion.active; i++) frame();
    expect(xs()).toEqual([50, 50]);
    expect(tree.findLayout("root/bar")?.x).toBe(50);
  });

  test("ctx.presence fades a Portal in, and out of the tree once closed", () => {
    let open = true;
    const tree = new UiTree((ctx) => ({
      children: ctx.presence("root/menu", open).mounted
        ? [
            {
              key: "menu",
              portal: { layer: "overlay" },
              presence: "fade-slide",
              style: { left: 20, top: 20, width: 10, height: 10, background: BLUE },
            },
          ]
        : [],
    }));
    const list = new UiInstanceList();
    let time = 0;
    const frame = () => {
      time += 1 / 60;
      return tree.paint(list, { ...target(), time });
    };
    frame();
    frame();
    const alpha = () => fills(list)[0]?.[3] ?? 0;
    const y = () => list.instances[1] ?? Number.NaN;
    expect(alpha()).toBeGreaterThan(0);
    expect(alpha()).toBeLessThan(1);
    // A Portal without an anchor slides down into place.
    expect(y()).toBeLessThan(20);
    for (let i = 0; i < 60 && tree.motion.active; i++) frame();
    expect([alpha(), y()]).toEqual([1, 20]);

    open = false;
    tree.invalidate();
    frame();
    frame();
    expect(alpha()).toBeLessThan(1);
    expect(tree.findNode("root/menu")).toBeDefined();
    for (let i = 0; i < 60 && tree.motion.active; i++) frame();
    expect(tree.findNode("root/menu")).toBeUndefined();
    expect(list.count).toBe(0);
    expect(frame().changed).toBe(false);
  });

  test("a tooltip fades in, a hidden one fades out and leaves the tree, and one shown instantly does not fade in", () => {
    const tree = new UiTree({
      key: "root",
      children: [
        { key: "a", tooltip: { title: "A" }, style: { width: 10, height: 10 } },
        { key: "b", tooltip: { title: "B" }, style: { width: 10, height: 10 } },
      ],
    });
    tree.tooltipView = (tip) => ({
      key: "tip",
      name: tip.title,
      style: { width: 10, height: 10, background: BLUE },
    });
    const list = new UiInstanceList();
    let time = 0;
    const frame = () => {
      time += 1 / 60;
      return tree.paint(list, { ...target(), time });
    };
    const alpha = () => fills(list)[0]?.[3] ?? 0;
    frame();
    tree.showTooltip("root/a");
    frame();
    frame();
    expect(alpha()).toBeGreaterThan(0);
    expect(alpha()).toBeLessThan(1);
    for (let i = 0; i < 60 && tree.motion.active; i++) frame();
    expect(alpha()).toBe(1);

    tree.showTooltip(null);
    frame();
    frame();
    expect(alpha()).toBeGreaterThan(0);
    expect(alpha()).toBeLessThan(1);
    for (let i = 0; i < 60 && tree.motion.active; i++) frame();
    expect(tree.findKey("tip")).toBeUndefined();
    expect(list.count).toBe(0);

    tree.showTooltip("root/b", true);
    frame();
    expect([tree.findKey("tip")?.node.name, alpha()]).toEqual(["B", 1]);
  });

  test("a tooltip opens 8 below its node, or on the side its placement names", () => {
    const tip = (placement?: UiPlacement): UiNode => ({
      key: "root",
      style: { width: 200, height: 200, padding: 50 },
      children: [
        {
          key: "a",
          tooltip: { title: "A", ...(placement && { placement }) },
          style: { width: 20, height: 20 },
        },
      ],
    });
    const shown = (placement?: UiPlacement) => {
      const tree = new UiTree(tip(placement), 200, 200);
      tree.tooltipView = () => ({ key: "tip", style: { width: 10, height: 10 } });
      tree.showTooltip("root/a", true);
      tree.paint(new UiInstanceList(), target());
      const at = tree.findKey("tip");
      return [at?.x, at?.y];
    };
    expect(shown()).toEqual([55, 78]);
    expect(shown("top")).toEqual([55, 32]);
  });

  test("a label its box cuts short has a tooltip of its full text; one that fits has none", () => {
    const label = (key: string, width: number): UiNode => ({
      key,
      style: { width, height: 20 },
      text: { content: "Hello wonderful world", style: { family: "ui", size: 14, lineHeight: 19 } },
    });
    const tree = new UiTree(
      {
        key: "root",
        style: { alignItems: "start" },
        children: [label("cut", 60), label("full", 400)],
      },
      400,
      200,
    );
    const shown: string[] = [];
    tree.tooltipView = (tip) => {
      shown.push(tip.title);
      return { key: "tip", style: { width: 10, height: 10 } };
    };
    tree.paint(new UiInstanceList(), target());
    expect(tree.hitTestTooltip(10, 30)).toBeUndefined();
    expect(tree.hitTestTooltip(10, 10)?.id).toBe("root/cut");
    tree.showTooltip("root/cut", true);
    tree.paint(new UiInstanceList(), target());
    expect(shown).toEqual(["Hello wonderful world"]);
  });

  test("a Portal paints over base content that comes after it in the tree", () => {
    const pop: UiNode = {
      key: "pop",
      portal: { layer: "overlay" },
      style: { width: 10, height: 10, background: BLUE },
    };
    const tree = new UiTree({ children: [pop, box("panel", [], { background: RED })] });
    const list = new UiInstanceList();
    tree.paint(list, target());
    expect(fills(list)).toEqual([RED, BLUE]);
  });

  test("a label too long for its box ends in an ellipsis inside the box", () => {
    const label = (width: number): UiNode => ({
      style: { width, height: 20 },
      text: { content: "Hello wonderful world", style: { family: "ui", size: 14, lineHeight: 19 } },
    });
    const glyphs = (width: number) => {
      const list = new UiInstanceList();
      new UiTree({ style: { alignItems: "start" }, children: [label(width)] }).paint(
        list,
        target(),
      );
      return Array.from({ length: list.count }, (_, i) => list.instances.subarray(i * FLOATS));
    };
    const cut = glyphs(60);
    expect(cut.length).toBeLessThan(glyphs(400).length);
    for (const g of cut) expect((g[0] ?? 0) + (g[2] ?? 0)).toBeLessThanOrEqual(61);
  });

  test("a centered label paints its line in the middle of its box, once", () => {
    const list = new UiInstanceList();
    const style = { family: "ui", size: 14, lineHeight: 19 };
    new UiTree({
      style: { alignItems: "start" },
      children: [
        { style: { width: 80, height: 20 }, text: { content: "Hi", style, align: "center" } },
      ],
    }).paint(list, target());
    const quads = Array.from({ length: list.count }, (_, i) =>
      list.instances.subarray(i * FLOATS, i * FLOATS + 4),
    );
    const left = Math.min(...quads.map((q) => q[0] ?? 0));
    const right = Math.max(...quads.map((q) => (q[0] ?? 0) + (q[2] ?? 0)));
    expect(Math.abs((left + right) / 2 - 40)).toBeLessThanOrEqual(1);
  });

  test("an end-aligned label paints all of its text flush with its box's right edge", () => {
    const list = new UiInstanceList();
    const style = { family: "mono", size: 11, lineHeight: 16 };
    new UiTree({
      style: { alignItems: "start" },
      children: [
        { style: { width: 40, height: 16 }, text: { content: "≥ 3", style, align: "end" } },
      ],
    }).paint(list, target());
    const quads = Array.from({ length: list.count }, (_, i) =>
      list.instances.subarray(i * FLOATS, i * FLOATS + 4),
    );
    expect(quads).toHaveLength(2);
    const right = Math.max(...quads.map((q) => (q[0] ?? 0) + (q[2] ?? 0)));
    expect(right).toBeLessThanOrEqual(40);
    expect(right).toBeGreaterThanOrEqual(38);
  });
});

describe("icons", () => {
  const atlas = new GlyphAtlas(engine);
  /** Slot a, the device-pixel quad, of each instance. */
  const quads = (list: UiInstanceList) =>
    Array.from({ length: list.count }, (_, i) => [
      ...list.instances.subarray(i * FLOATS, i * FLOATS + 4),
    ]);

  test("an icon node is as big as its size tier and does not shrink in a crowded row", () => {
    const tree = new UiTree(
      {
        style: { flexDirection: "row", alignItems: "start", width: 30 },
        children: [
          icon("add", 20),
          {
            text: {
              content: "A label wider than the row",
              style: { family: "ui", size: 12, lineHeight: 16 },
            },
          },
        ],
      },
      100,
      100,
    );
    const [, laid] = tree.layout();
    expect([laid?.width, laid?.height]).toEqual([20, 20]);
  });

  test("an icon draws its glyph at round(size x scale), its em box centered on whole device pixels", () => {
    const s = 1.25;
    const tree = new UiTree(
      {
        style: { color: RED },
        children: [
          {
            ...icon("record", 16),
            style: { position: "absolute", left: 4, top: 6, width: 21, height: 21 },
          },
        ],
      },
      100,
      100,
      s,
    );
    const list = new UiInstanceList();
    tree.paint(list, { width: 125, height: 125, scale: s, atlas });
    // The box snaps to 5..31 x 8..34 device pixels; the 20 px em box starts 3 px in: at (8, 11).
    const inst = engine.primary({ family: "icon", size: 16 });
    const r = engine.rasterize(
      inst,
      engine.glyphFor(inst, iconCodePoint("record", 16)),
      20 * 64,
      0,
    );
    expect(quads(list)).toEqual([[8 + r.left, 11 + 20 - r.top, r.width, r.height]]);
    expect(fills(list)).toEqual([RED]);
  });

  test("an icon takes the color of its nearest ancestor that sets one, hover included, without a rebuild", () => {
    let builds = 0;
    const tree = new UiTree(() => {
      builds++;
      return {
        style: { color: GREEN },
        children: [
          {
            key: "btn",
            role: "button",
            onClick: () => {},
            style: { width: 24, height: 24, color: RED },
            variants: { hover: { color: BLUE } },
            children: [{ children: [icon("close")] }],
          },
          { key: "plain", children: [icon("add")] },
        ],
      };
    });
    const ctrl = new UiInteractionController();
    const list = new UiInstanceList();
    const at = { width: 100, height: 100, scale: 1, atlas, controller: ctrl };
    tree.paint(list, at);
    expect(fills(list)).toEqual([RED, GREEN]);
    ctrl.dispatchEvent(tree, {
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 0,
      x: 10,
      y: 10,
      button: 0,
      buttons: 0,
      modifiers: 0,
    });
    tree.paint(list, at);
    expect(fills(list)).toEqual([BLUE, GREEN]);
    expect(builds).toBe(1);
  });
});
