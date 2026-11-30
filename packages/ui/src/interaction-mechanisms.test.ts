import {
  createHostInputQueue,
  type HostInputEvent,
  InputModifier,
  type Optional,
} from "@icicle-engine/core";
import { layoutText, type ShapedGlyph, type Shaper, type TextEngine } from "@icicle-engine/text";
import { describe, expect, test } from "vitest";
import { formatChord, inSafeTriangle, UiSurface } from "./ui-surface.ts";
import { type UiDragPayload, type UiKeyEvent, type UiNode, UiTree } from "./ui-tree.ts";

/** Monospace: every character advances 5 px at size 10. */
const stub: Shaper = {
  shape: (text) =>
    [...text].map(
      (c, i): ShapedGlyph => ({
        instance: 1,
        glyph: c.codePointAt(0) as number,
        cluster: i,
        xAdvance: 500,
        xOffset: 0,
        yOffset: 0,
      }),
    ),
  metrics: () => ({
    upem: 1000,
    ascender: 800,
    descender: 200,
    lineGap: 0,
    xHeight: 500,
    capHeight: 700,
  }),
  primary: () => 1,
};
const engine: Pick<TextEngine, "layout"> = {
  layout: (content, style, options) => layoutText(stub, content, style, options),
};
const TEXT = { family: "ui", size: 10, lineHeight: 10 } as const;

const pointer = (
  phase: "down" | "move" | "up" | "cancel",
  x: number,
  y: number,
  {
    button = 0,
    buttons,
    modifiers = 0,
  }: { button?: number; buttons?: number; modifiers?: number } = {},
): HostInputEvent => ({
  kind: "pointer",
  window: "main",
  phase,
  pointerId: 1,
  x,
  y,
  button: phase === "move" ? -1 : button,
  buttons: buttons ?? (phase === "down" ? (button === 2 ? 2 : 1) : 0),
  modifiers,
});
const drag = (x: number, y: number) => pointer("move", x, y, { buttons: 1 });
const key = (k: string, code = "", modifiers = 0): HostInputEvent => ({
  kind: "key",
  window: "main",
  phase: "down",
  code: code || (k.length === 1 ? `Key${k.toUpperCase()}` : k),
  key: k,
  repeat: false,
  modifiers,
});
const text = (t: string): HostInputEvent => ({ kind: "text", window: "main", text: t });

const abs = (left: number, top: number, width: number, height: number) => ({
  position: "absolute" as const,
  left,
  top,
  width,
  height,
});

/** A tree laid out at 200 x 200, its Surface on a clock the test moves, and a send helper. */
function setup(root: UiNode | ((ctx: never) => UiNode)) {
  const tree = new UiTree(root as UiNode, 200, 200);
  tree.layout(engine);
  let time = 0;
  const surface = new UiSurface(tree, { now: () => time });
  const host = createHostInputQueue();
  const send = (...events: HostInputEvent[]) => {
    for (const e of events) surface.dispatch(e, host);
  };
  const frame = (ms = 0) => {
    time += ms;
    tree.layout(engine);
    return surface.update(host);
  };
  return { tree, surface, host, send, frame, at: () => time };
}

describe("pointer events", () => {
  test("pointer down bubbles from the node under the pointer to the root until a handler stops it", () => {
    const log: string[] = [];
    const root: UiNode = {
      key: "root",
      onPointerDown: () => log.push("root"),
      children: [
        {
          key: "row",
          style: abs(0, 0, 100, 20),
          onPointerDown: (e) => {
            log.push(`row<-${e.targetId}`);
            if (e.modifiers) e.stop();
          },
          children: [
            { key: "label", text: { content: "Hi", style: TEXT }, style: abs(0, 0, 50, 20) },
          ],
        },
      ],
    };
    const { send } = setup(root);
    send(pointer("down", 10, 10), pointer("up", 10, 10));
    expect(log).toEqual(["row<-root/row/label", "root"]);
    log.length = 0;
    send(pointer("down", 10, 10, { modifiers: InputModifier.Shift }), pointer("up", 10, 10));
    expect(log).toEqual(["row<-root/row/label"]);
  });

  test("the hover path is the node under the pointer and every ancestor, with enter and leave", () => {
    const log: string[] = [];
    const root: UiNode = {
      key: "root",
      children: [
        {
          key: "row",
          style: abs(0, 0, 100, 20),
          onPointerEnter: () => log.push("enter row"),
          onPointerLeave: () => log.push("leave row"),
          children: [{ key: "btn", role: "button", style: abs(60, 0, 20, 20) }],
        },
      ],
    };
    const { send, surface } = setup(root);
    send(pointer("move", 70, 10));
    expect([...surface.state.hovered]).toEqual(["root/row/btn", "root/row", "root"]);
    expect(surface.state.hoveredId).toBe("root/row/btn");
    send(pointer("move", 10, 10));
    expect([...surface.state.hovered]).toEqual(["root/row", "root"]);
    send(pointer("move", 150, 150));
    expect(surface.state.hovered.size).toBe(0);
    expect(log).toEqual(["enter row", "leave row"]);
  });

  test("a click needs the release inside the pressed node; moving past 4 px makes it a drag, not a click", () => {
    let clicks = 0;
    const { send } = setup({
      key: "root",
      children: [{ key: "b", role: "button", style: abs(0, 0, 50, 50), onClick: () => clicks++ }],
    });
    send(pointer("down", 10, 10), drag(13, 10), pointer("up", 13, 10));
    expect(clicks).toBe(1);
    send(pointer("down", 10, 10), drag(15, 10), drag(10, 10), pointer("up", 10, 10));
    expect(clicks).toBe(1);
    send(pointer("down", 10, 10), drag(80, 80), pointer("up", 80, 80));
    expect(clicks).toBe(1);
  });

  test("presses within 400 ms and 4 px count up clickCount; a later or farther press starts over", () => {
    const counts: number[] = [];
    const { send, frame } = setup({
      key: "root",
      children: [
        {
          key: "b",
          role: "button",
          style: abs(0, 0, 50, 50),
          onClick: (e) => counts.push(e.clickCount),
        },
      ],
    });
    const click = (x: number) => send(pointer("down", x, 10), pointer("up", x, 10));
    click(10);
    frame(100);
    click(12);
    frame(100);
    click(12);
    frame(500);
    click(12);
    frame(100);
    click(30);
    expect(counts).toEqual([1, 2, 3, 1, 1]);
  });

  test("a press captures the pointer: moves and the release go to the pressed node wherever the pointer is", () => {
    const moves: number[] = [];
    let ups = 0;
    const { send, surface } = setup({
      key: "root",
      children: [
        {
          key: "slider",
          role: "slider",
          style: abs(0, 0, 50, 10),
          onDrag: (e) => moves.push(e.dx),
          onPointerUp: () => ups++,
        },
        { key: "other", role: "button", style: abs(0, 100, 50, 50) },
      ],
    });
    send(pointer("down", 5, 5), drag(120, 120), drag(130, 120));
    expect(surface.state.capturedId).toBe("root/slider");
    expect(moves).toEqual([115, 10]);
    send(pointer("up", 130, 120));
    expect([surface.state.capturedId, ups]).toEqual([null, 1]);
  });

  test("capture with pointerLock locks the Host pointer and reads relative motion until the release", () => {
    const moves: number[] = [];
    const { send, host } = setup({
      key: "root",
      children: [
        {
          key: "scrub",
          interactive: true,
          style: abs(0, 0, 50, 10),
          onPointerDown: (e) => e.capture({ pointerLock: true }),
          onDrag: (e) => moves.push(e.dx),
        },
      ],
    });
    send(pointer("down", 5, 5));
    expect(host.pointerLocks.get("main")).toBe(true);
    send({ ...(drag(5, 5) as Extract<HostInputEvent, { kind: "pointer" }>), dx: 7, dy: 0 });
    expect(moves).toEqual([7]);
    send(pointer("up", 5, 5));
    expect(host.pointerLocks.get("main")).toBe(false);
  });

  test("a refused pointer lock sends no dx, so the drag reads the moves from the pointer position", () => {
    const moves: number[] = [];
    const { send } = setup({
      key: "root",
      children: [
        {
          key: "scrub",
          interactive: true,
          style: abs(0, 0, 50, 10),
          onPointerDown: (e) => e.capture({ pointerLock: true }),
          onDrag: (e) => moves.push(e.dx),
        },
      ],
    });
    send(pointer("down", 5, 5), drag(9, 5), drag(12, 5));
    expect(moves).toEqual([4, 3]);
  });

  test("Esc cancels a captured gesture and tells the node to put things back; no click follows", () => {
    const log: string[] = [];
    const { send, surface } = setup({
      key: "root",
      children: [
        {
          key: "field",
          role: "slider",
          style: abs(0, 0, 50, 10),
          onPointerCancel: () => log.push("cancel"),
          onClick: () => log.push("click"),
        },
      ],
    });
    send(pointer("down", 5, 5), key("Escape"), pointer("up", 5, 5));
    expect(log).toEqual(["cancel"]);
    expect(surface.state.capturedId).toBeNull();
  });

  test("cancelGesture cancels what Esc would: a captured gesture, but nothing without one", () => {
    const log: string[] = [];
    const { send, surface } = setup({
      key: "root",
      children: [
        {
          key: "field",
          role: "slider",
          style: abs(0, 0, 50, 10),
          interactive: true,
          onPointerCancel: () => log.push("cancel"),
          onPointerUp: () => log.push("up"),
        },
      ],
    });
    expect(surface.cancelGesture()).toBe(false);
    send(pointer("down", 5, 5));
    expect(surface.cancelGesture()).toBe(true);
    send(pointer("move", 9, 5, { buttons: 1 }), pointer("up", 9, 5));
    expect(log).toEqual(["cancel"]);
    expect(surface.state.capturedId).toBeNull();
  });

  test.each([
    ["the next frame", () => []],
    ["its release", () => [pointer("up", 9, 5)]],
  ])(
    "a node that leaves the tree while it holds the pointer is told to put things back, by %s",
    (_, events) => {
      const log: string[] = [];
      const field = (value: number): UiNode => ({
        key: "field",
        role: "slider",
        style: abs(0, 0, 50, 10),
        onDrag: () => log.push("drag"),
        onPointerUp: () => log.push("up"),
        onPointerCancel: () => log.push(`cancel ${value}`),
        onClick: () => log.push("click"),
      });
      const { tree, send, frame, surface, host } = setup({ key: "root", children: [field(1)] });
      send(pointer("down", 5, 5));
      tree.root = { key: "root", children: [field(2)] };
      frame();
      send(drag(9, 5));
      tree.root = { key: "root", children: [] };
      tree.layout(engine);
      for (const e of events()) surface.dispatch(e, host);
      frame();
      expect(log).toEqual(["drag", "cancel 2"]);
      expect([surface.state.capturedId, surface.cancelGesture()]).toEqual([null, false]);
    },
  );

  test("a pointer that is cancelled leaves every node it was on", () => {
    const log: string[] = [];
    const { send, surface, host } = setup({
      key: "root",
      onPointerLeave: () => log.push("leave root"),
      children: [
        {
          key: "a",
          role: "button",
          style: abs(0, 0, 50, 50),
          onPointerLeave: () => log.push("leave a"),
          onPointerUp: () => log.push("up"),
          onClick: () => log.push("click"),
        },
      ],
    });
    send(pointer("move", 5, 5), pointer("cancel", 5, 5));
    expect(log).toEqual(["leave a", "leave root"]);
    expect([surface.state.hoveredId, surface.state.hovered.size]).toEqual([null, 0]);
    // A pressed node hears its release first, without a click.
    send(pointer("down", 5, 5), pointer("cancel", 5, 5));
    expect(log.slice(2)).toEqual(["up", "leave a", "leave root"]);
    expect([surface.state.hovered.size, host.cursors.get("main")]).toEqual([0, "default"]);
  });

  test("a tooltip shows where the pointer reaches its node: not through pointerEvents none, under an icon, or outside a rounded corner", () => {
    const tip = (key: string, left: number, extra: Partial<UiNode> = {}): UiNode => ({
      key,
      tooltip: { title: key },
      style: { ...abs(left, 0, 40, 40), background: [1, 1, 1, 1] },
      ...extra,
    });
    const { send, surface } = setup({
      key: "root",
      children: [
        tip("through", 0, { pointerEvents: "none" }),
        tip("under", 50),
        { key: "icon", icon: { name: "search", size: 16 }, style: abs(50, 0, 20, 20) },
        tip("round", 100, { style: { ...abs(100, 0, 40, 40), radius: 20 } }),
        tip("slop", 150, { hitSlop: 4 }),
      ],
    });
    const at = (x: number, y: number) => {
      send(pointer("move", x, y));
      return surface.state.tooltipId;
    };
    expect(at(10, 10)).toBeNull();
    expect([at(55, 10), at(80, 30)]).toEqual([null, "root/under"]);
    expect([at(101, 1), at(120, 20)]).toEqual([null, "root/round"]);
    expect(at(147, 10)).toBe("root/slop");
  });

  test("a release the window never saw ends the captured gesture at the next event, as its release would", () => {
    const log: string[] = [];
    const { send } = setup({
      key: "root",
      children: [
        {
          key: "field",
          role: "slider",
          style: abs(0, 0, 50, 10),
          onPointerDown: () => log.push("down"),
          onPointerUp: () => log.push("up"),
          onClick: () => log.push("click"),
        },
      ],
    });
    send(pointer("down", 5, 5), pointer("move", 90, 90));
    expect(log).toEqual(["down", "up"]);
    send(pointer("down", 5, 5), pointer("down", 6, 5));
    expect(log).toEqual(["down", "up", "down", "up", "down"]);
  });

  test("another button pressed during a captured gesture reaches the capturing node, which keeps the capture", () => {
    const log: string[] = [];
    const { send, surface } = setup({
      key: "root",
      children: [
        {
          key: "field",
          interactive: true,
          style: abs(0, 0, 50, 10),
          onCapturePress: (e) => log.push(`press ${e.button}`),
          onPointerDown: () => log.push("down"),
        },
      ],
    });
    send(pointer("down", 5, 5), pointer("down", 6, 5, { button: 2, buttons: 3 }));
    expect(log).toEqual(["down", "press 2"]);
    expect(surface.state.capturedId).not.toBeNull();
  });

  test("the cursor is the nearest one on the hover path; a disabled node keeps the default", () => {
    const { send, host } = setup({
      key: "root",
      children: [
        {
          key: "split",
          style: { ...abs(0, 0, 50, 50), cursor: "ew-resize", background: [0, 0, 0, 1] },
          children: [
            { key: "label", text: { content: "x", style: TEXT }, style: abs(0, 0, 10, 10) },
          ],
        },
        { key: "off", role: "button", states: { disabled: true }, style: abs(100, 0, 50, 50) },
      ],
    });
    send(pointer("move", 5, 5));
    expect(host.cursors.get("main")).toBe("ew-resize");
    send(pointer("move", 120, 10));
    expect(host.cursors.get("main")).toBe("default");
  });

  test("a wheel over a toolbar on top of a viewport does not reach the viewport; over the toolbar's gaps it does", () => {
    let zooms = 0;
    const { send } = setup({
      key: "root",
      children: [
        { key: "viewport", style: abs(0, 0, 200, 200), onWheel: () => zooms++ },
        {
          key: "hud",
          style: abs(0, 0, 200, 40),
          children: [{ key: "tools", style: { ...abs(0, 0, 60, 30), background: [0, 0, 0, 1] } }],
        },
      ],
    });
    send({ kind: "wheel", window: "main", x: 10, y: 10, dx: 0, dy: 1, modifiers: 0 });
    expect(zooms).toBe(0);
    send({ kind: "wheel", window: "main", x: 100, y: 10, dx: 0, dy: 1, modifiers: 0 });
    expect(zooms).toBe(1);
  });
});

describe("drag and drop", () => {
  const payload: UiDragPayload = { kind: "assets", data: { paths: ["a.mesh"] }, label: "a.mesh" };
  const scene = (log: string[], accept = true): UiNode => ({
    key: "root",
    children: [
      {
        key: "asset",
        role: "listitem",
        style: abs(0, 0, 50, 20),
        drag: { payload: () => payload },
        onClick: () => log.push("click"),
      },
      {
        key: "field",
        style: abs(100, 0, 80, 20),
        drop: {
          accept: (p, at) =>
            accept && p.kind === "assets" ? { effect: "link", feedback: { x: at[0] } } : undefined,
          onDrop: (p, at, effect) => log.push(`drop ${p.label} at ${at[0]} ${effect}`),
        },
      },
    ],
  });

  test("past 4 px a drag starts with the source's payload; the accepting node under the pointer is its target and gets the drop", () => {
    const log: string[] = [];
    const { send, surface, tree } = setup(scene(log));
    send(pointer("down", 10, 10), drag(12, 10));
    expect(surface.state.drag).toBeNull();
    send(drag(20, 10));
    expect(surface.state.drag).toMatchObject({ payload, sourceId: "root/asset", targetId: null });
    send(drag(120, 10));
    expect(surface.state.drag).toMatchObject({
      targetId: "root/field",
      effect: "link",
      feedback: { x: 120 },
    });
    tree.layout(engine);
    expect(tree.findLayout("~drag")).toMatchObject({ layer: "drag", x: 132, y: 22 });
    send(pointer("up", 120, 10));
    expect(log).toEqual(["drop a.mesh at 120 link"]);
    expect(surface.state.drag).toBeNull();
    tree.layout(engine);
    expect(tree.findLayout("~drag")).toBeUndefined();
  });

  test("over a node that refuses the payload the cursor says not-allowed and nothing drops", () => {
    const log: string[] = [];
    const { send, host } = setup(scene(log, false));
    send(pointer("down", 10, 10), drag(20, 10), drag(120, 10));
    expect(host.cursors.get("main")).toBe("not-allowed");
    send(pointer("up", 120, 10));
    expect(log).toEqual([]);
  });

  test("a target that learns what is under a resting drag takes it once asked again, and gets the drop", () => {
    const log: string[] = [];
    let takes = false;
    const root: UiNode = {
      key: "root",
      children: [
        {
          key: "asset",
          style: abs(0, 0, 50, 20),
          drag: { payload: () => payload },
        },
        {
          key: "view",
          style: abs(100, 0, 80, 20),
          drop: {
            accept: () => (takes ? "copy" : undefined),
            onDrop: (_p, _at, effect) => log.push(`drop ${effect}`),
          },
        },
      ],
    };
    const { send, surface, host } = setup(root);
    send(pointer("down", 10, 10), drag(20, 10), drag(120, 10));
    expect(host.cursors.get("main")).toBe("not-allowed");
    takes = true;
    surface.retarget();
    expect(surface.state.drag).toMatchObject({ targetId: "root/view", effect: "copy" });
    expect(host.cursors.get("main")).toBe("default");
    send(pointer("up", 120, 10));
    expect(log).toEqual(["drop copy"]);
  });

  test("a drag held near a scroll container's edge scrolls it, faster nearer the edge", () => {
    const { send, frame, tree } = setup({
      key: "root",
      children: [
        {
          key: "src",
          role: "listitem",
          style: abs(150, 0, 40, 20),
          drag: { payload: () => payload },
        },
        {
          key: "list",
          style: { ...abs(0, 0, 100, 100), overflow: "scroll", flexDirection: "column" },
          children: Array.from({ length: 20 }, (_, i) => ({ key: i, style: { height: 20 } })),
        },
      ],
    });
    send(pointer("down", 160, 10), drag(50, 50));
    frame(100);
    expect(tree.scrollPosition("root/list")[1]).toBe(0);
    send(drag(50, 98));
    frame(100);
    const near = tree.scrollPosition("root/list")[1];
    // 20 + 980 (1 - 2/24)^2 px/s for 0.1 s.
    expect(near).toBeCloseTo((20 + 980 * (22 / 24) ** 2) * 0.1, 3);
    send(drag(50, 90));
    frame(100);
    expect(tree.scrollPosition("root/list")[1] - near).toBeLessThan(near);
  });

  test("Esc and the window's blur cancel a drag without dropping", () => {
    const log: string[] = [];
    const { send, surface } = setup(scene(log));
    send(pointer("down", 10, 10), drag(120, 10), key("Escape"), pointer("up", 120, 10));
    send(pointer("down", 10, 10), drag(120, 10));
    send({ kind: "focus", window: "main", focused: false });
    expect(surface.state.drag).toBeNull();
    expect(log).toEqual([]);
  });

  test("files dropped from the system land on the accepting node under them as a files payload", () => {
    const got: UiDragPayload[] = [];
    const { send } = setup({
      key: "root",
      children: [
        {
          key: "assets",
          style: abs(0, 0, 100, 100),
          drop: {
            accept: (p) => (p.kind === "files" ? "copy" : undefined),
            onDrop: (p) => got.push(p),
          },
        },
      ],
    });
    send({ kind: "drop", window: "main", x: 10, y: 10, paths: ["/tmp/a.png", "/tmp/b.png"] });
    expect(got).toEqual([
      { kind: "files", data: { paths: ["/tmp/a.png", "/tmp/b.png"] }, label: "a.png +1" },
    ]);
  });
});

describe("focus", () => {
  const button = (k: string, x: number, extra: Partial<UiNode> = {}): UiNode => ({
    key: k,
    role: "button",
    name: k,
    style: abs(x, 0, 20, 20),
    ...extra,
  });

  test("Tab goes through focusable nodes in tree order, not paint order, and wraps", () => {
    const { send, surface } = setup({
      key: "root",
      children: [button("a", 100), button("b", 0), button("c", 50)],
    });
    const order: Optional<string>[] = [];
    for (let i = 0; i < 4; i++) {
      send(key("Tab"));
      order.push(surface.state.focusedId ?? undefined);
    }
    expect(order).toEqual(["root/a", "root/b", "root/c", "root/a"]);
    send(key("Tab", "Tab", InputModifier.Shift));
    expect(surface.state.focusedId).toBe("root/c");
  });

  test("the focus ring shows after a keyboard move, not after a press; a text field shows it either way", () => {
    const { send, surface } = setup({
      key: "root",
      children: [
        button("a", 0),
        { key: "name", textInput: { value: "" }, style: abs(0, 50, 100, 20) },
      ],
    });
    send(pointer("down", 5, 5), pointer("up", 5, 5));
    expect([surface.state.focusedId, surface.state.focusVisible]).toEqual(["root/a", false]);
    send(key("Tab"));
    expect([surface.state.focusedId, surface.state.focusVisible]).toEqual(["root/name", true]);
    send(key("Tab"));
    expect(surface.state.focusVisible).toBe(true);
    send(pointer("down", 5, 55), pointer("up", 5, 55));
    expect([surface.state.focusedId, surface.state.focusVisible]).toEqual(["root/name", true]);
  });

  test("a composite is one Tab stop; arrow keys rove inside it, Home and End go to its ends, a menu wraps", () => {
    const item = (k: string, y: number, extra: Partial<UiNode> = {}): UiNode => ({
      key: k,
      role: "menuitem",
      name: k,
      style: abs(0, y, 80, 20),
      ...extra,
    });
    const { send, surface } = setup({
      key: "root",
      children: [
        button("before", 150),
        {
          key: "menu",
          role: "menu",
          style: abs(0, 0, 80, 80),
          children: [
            item("one", 0),
            item("two", 20, { states: { disabled: true } }),
            item("three", 40),
          ],
        },
        button("after", 170),
      ],
    });
    send(key("Tab"), key("Tab"));
    expect(surface.state.focusedId).toBe("root/menu/one");
    send(key("ArrowDown"));
    // A disabled item is stepped on, so its reason can be read.
    expect(surface.state.focusedId).toBe("root/menu/two");
    send(key("ArrowDown"), key("ArrowDown"));
    expect(surface.state.focusedId).toBe("root/menu/one");
    send(key("End"));
    expect(surface.state.focusedId).toBe("root/menu/three");
    send(key("Tab"));
    expect(surface.state.focusedId).toBe("root/after");
    send(key("Tab", "Tab", InputModifier.Shift));
    // The composite's Tab stop is the item it last had.
    expect(surface.state.focusedId).toBe("root/menu/three");
  });

  test("letters typed within 500 ms find the next list item starting with them; the same letter cycles", () => {
    const row = (name: string, y: number): UiNode => ({
      key: name,
      role: "listitem",
      style: abs(0, y, 80, 10),
      children: [{ key: "label", text: { content: name, style: TEXT } }],
    });
    const { send, surface, frame } = setup({
      key: "root",
      children: [
        {
          key: "list",
          role: "list",
          style: abs(0, 0, 80, 60),
          children: [row("Camera", 0), row("Cube", 10), row("Light", 20), row("Cone", 30)],
        },
      ],
    });
    send(key("Tab"), key("c"));
    expect(surface.state.focusedId).toBe("root/list/Cube");
    send(key("c"));
    expect(surface.state.focusedId).toBe("root/list/Cone");
    frame(600);
    send(key("l"));
    expect(surface.state.focusedId).toBe("root/list/Light");
    frame(600);
    send(key("c"), key("a"));
    expect(surface.state.focusedId).toBe("root/list/Camera");
  });

  test("Tab cycles inside the focused Panel; cyclePanels moves to the next Panel and back to where its focus was, and no key does", () => {
    const panel = (id: string, x: number, children: UiNode[]): UiNode => ({
      key: id,
      panel: id,
      style: abs(x, 0, 90, 100),
      children,
    });
    const { send, surface } = setup({
      key: "root",
      children: [
        panel("hierarchy", 0, [button("h1", 0), button("h2", 30)]),
        panel("inspector", 100, [button("i1", 0)]),
      ],
    });
    send(key("F6"));
    expect(surface.state.focusedId).toBe(null);
    surface.cyclePanels(false);
    expect(surface.state.focusedId).toBe("root/hierarchy/h1");
    send(key("Tab"), key("Tab"));
    expect(surface.state.focusedId).toBe("root/hierarchy/h1");
    send(key("Tab"));
    expect(surface.focusedPanel()).toBe("hierarchy");
    surface.cyclePanels(false);
    expect([surface.state.focusedId, surface.focusedPanel()]).toEqual([
      "root/inspector/i1",
      "inspector",
    ]);
    surface.cyclePanels(true);
    expect(surface.state.focusedId).toBe("root/hierarchy/h2");
  });

  test("a press anywhere in a Panel focuses it: the control pressed, or the Panel's default target", () => {
    const { send, surface } = setup({
      key: "root",
      children: [
        {
          key: "assets",
          panel: "assets",
          style: { ...abs(0, 0, 100, 100), background: [0, 0, 0, 1] },
          children: [button("filter", 0), { ...button("grid", 40), defaultFocus: true }],
        },
      ],
    });
    send(pointer("down", 50, 80), pointer("up", 50, 80));
    expect([surface.state.focusedId, surface.focusedPanel()]).toEqual([
      "root/assets/grid",
      "assets",
    ]);
    send(pointer("down", 5, 5), pointer("up", 5, 5));
    expect(surface.state.focusedId).toBe("root/assets/filter");
  });

  test("a modal Portal keeps Tab inside it; a non-modal overlay closes when Tab leaves it and the focus goes back to its opener", () => {
    let open: false | "modal" | "popover" = "modal";
    const dismissed: string[] = [];
    const { send, surface, tree, frame } = setup(() => ({
      key: "root",
      children: [
        button("opener", 0),
        ...(open
          ? [
              {
                key: "pop",
                portal: {
                  layer: "overlay" as const,
                  modal: open === "modal",
                  onDismiss: (reason: string) => {
                    dismissed.push(reason);
                    open = false;
                    tree.invalidate();
                  },
                },
                style: abs(50, 50, 100, 100),
                children: [button("x", 0), button("y", 30)],
              },
            ]
          : []),
      ],
    }));
    tree.invalidate();
    frame();
    send(key("Tab"), key("Tab"), key("Tab"));
    expect(surface.state.focusedId).toBe("root/pop/x");

    open = "popover";
    tree.invalidate();
    frame();
    surface.focus("root/opener");
    send(key("Tab"));
    expect(surface.state.focusedId).toBe("root/opener");
    surface.focus("root/pop/x");
    send(key("Tab"), key("Tab"));
    expect(dismissed).toEqual(["tab"]);
    frame();
    expect(surface.state.focusedId).toBe("root/opener");
  });

  test("a submenu and its menu fading out together hand the focus back to the menu's opener", () => {
    let open = true;
    const overlay = (k: string, x: number, item: string): UiNode => ({
      key: k,
      presence: "fade",
      portal: { layer: "overlay" },
      style: abs(x, 0, 40, 40),
      children: [button(item, 0)],
    });
    const { surface, tree, frame } = setup(
      (ctx: { presence: (id: string, open: boolean) => { mounted: boolean } }) => ({
        key: "root",
        children: [
          button("opener", 0),
          ...(ctx.presence("root/menu", open).mounted ? [overlay("menu", 40, "item")] : []),
          ...(ctx.presence("root/sub", open).mounted ? [overlay("sub", 80, "subitem")] : []),
        ],
      }),
    );
    tree.invalidate();
    frame();
    for (const id of ["root/opener", "root/menu/item", "root/sub/subitem"]) surface.focus(id);
    open = false;
    tree.invalidate();
    frame();
    expect(surface.state.focusedId).toBe("root/opener");
  });

  test("a closed Portal whose opener went, such as a text box that became its value again, hands the focus to the first focusable node beside where it was", () => {
    let editing = true;
    let open = true;
    const { surface, tree, frame } = setup(() => ({
      key: "root",
      children: [
        {
          key: "field",
          style: abs(0, 0, 100, 20),
          children: [editing ? button("edit", 0) : button("box", 0)],
        },
        ...(open
          ? [{ key: "menu", portal: { layer: "overlay" as const }, children: [button("item", 40)] }]
          : []),
      ],
    }));
    tree.invalidate();
    frame();
    surface.focus("root/field/edit");
    surface.focus("root/menu/item");
    editing = false;
    tree.invalidate();
    frame();
    open = false;
    tree.invalidate();
    frame();
    expect(surface.state.focusedId).toBe("root/field/box");
  });

  test("autoFocus takes the focus when the node appears", () => {
    let shown = false;
    const { surface, tree, frame } = setup(() => ({
      key: "root",
      children: shown ? [button("first", 0, { autoFocus: true })] : [],
    }));
    frame();
    shown = true;
    tree.invalidate();
    frame();
    expect(surface.state.focusedId).toBe("root/first");
  });

  test("arrow keys in a virtual list move by row index and scroll an unbuilt row in before focusing it", () => {
    let focused = -1;
    const rows = Array.from(
      { length: 1000 },
      (_, i): UiNode => ({
        key: i,
        role: "listitem",
        name: `Row ${i}`,
        onFocus: () => {
          focused = i;
        },
      }),
    );
    const { send, surface, tree, frame } = setup({
      key: "root",
      children: [
        {
          key: "list",
          role: "list",
          style: { ...abs(0, 0, 100, 100), overflow: "scroll" },
          virtual: { count: 1000, rowHeight: 20, overscan: 0, item: (i) => rows[i] as UiNode },
        },
      ],
    });
    frame();
    send(key("Tab"));
    expect(surface.state.focusedId).toBe("root/list/0");
    send(key("End"));
    frame();
    expect([surface.state.focusedId, focused]).toEqual(["root/list/999", 999]);
    expect(tree.scrollPosition("root/list")[1]).toBe(999 * 20 + 20 - 100);
    send(key("Home"), key("ArrowDown"));
    frame();
    expect(surface.state.focusedId).toBe("root/list/1");
    send(key("PageDown"));
    frame();
    expect(surface.state.focusedId).toBe("root/list/5");
  });
});

describe("keyboard routing", () => {
  test("chords are canonical: Ctrl, Alt, Shift, Meta; letters by key, the rest by physical code", () => {
    expect(formatChord("z", "KeyZ", InputModifier.Control | InputModifier.Shift)).toBe(
      "Ctrl+Shift+Z",
    );
    expect(formatChord("+", "Equal", InputModifier.Control | InputModifier.Shift)).toBe(
      "Ctrl+Shift+=",
    );
    expect(formatChord("!", "Digit1", InputModifier.Shift | InputModifier.Alt)).toBe("Alt+Shift+1");
    expect(formatChord("ArrowUp", "ArrowUp", 0)).toBe("Up");
    expect(formatChord(" ", "Space", InputModifier.Control)).toBe("Ctrl+Space");
  });

  test("a key goes to the focused node and its ancestors, then the focused Panel's Shortcuts, then global ones", () => {
    const log: string[] = [];
    const { send, surface } = setup({
      key: "root",
      children: [
        {
          key: "hierarchy",
          panel: "hierarchy",
          style: abs(0, 0, 100, 100),
          onKeyDown: (e) => {
            log.push(`panel node ${e.chord}`);
            if (e.chord === "F2") e.stop();
          },
          children: [{ key: "tree", role: "button", style: abs(0, 0, 50, 50) }],
        },
      ],
    });
    surface.keyRouting = {
      panel: (chord, panel) => {
        log.push(`${panel} ${chord}`);
        return chord === "Delete";
      },
      global: (chord) => {
        log.push(`global ${chord}`);
        return true;
      },
    };
    surface.focus("root/hierarchy/tree");
    send(key("F2"), key("Delete"), key("s", "KeyS", InputModifier.Control));
    expect(log).toEqual([
      "panel node F2",
      "panel node Delete",
      "hierarchy Delete",
      "panel node Ctrl+S",
      "hierarchy Ctrl+S",
      "global Ctrl+S",
    ]);
  });

  test("a text field takes printable keys and editing chords before any Shortcut", () => {
    const shortcuts: string[] = [];
    const { send, surface, tree } = setup({
      key: "root",
      children: [{ key: "f", textInput: { value: "" }, style: abs(0, 0, 100, 20) }],
    });
    surface.keyRouting = { global: (c) => shortcuts.push(c) > 0 };
    surface.focus("root/f", "pointer");
    send(key("w"), text("w"), key("z", "KeyZ", InputModifier.Control), key("F5"));
    expect(shortcuts).toEqual(["F5"]);
    expect(surface.displayTextFor(tree.findLayout("root/f") as never)).toBe("");
  });

  test("an open overlay keeps keys from Shortcuts; Esc closes only the top one", () => {
    const closed: string[] = [];
    const shortcuts: string[] = [];
    const menu = (k: string): UiNode => ({
      key: k,
      portal: { layer: "overlay", onDismiss: (r) => closed.push(`${k} ${r}`) },
      style: abs(0, 0, 50, 50),
    });
    const { send, surface } = setup({ key: "root", children: [menu("menu"), menu("submenu")] });
    surface.keyRouting = { global: (c) => shortcuts.push(c) > 0 };
    send(key("s", "KeyS", InputModifier.Control), key("Escape"));
    expect(shortcuts).toEqual([]);
    expect(closed).toEqual(["submenu escape"]);
  });

  test("a press outside every overlay closes them all and is not passed on; a right press is", () => {
    const closed: string[] = [];
    let clicks = 0;
    const { send } = setup({
      key: "root",
      children: [
        {
          key: "under",
          role: "button",
          style: abs(100, 100, 50, 50),
          onClick: () => clicks++,
          onRightClick: () => clicks++,
        },
        {
          key: "menu",
          portal: { layer: "overlay", onDismiss: (r) => closed.push(r) },
          style: { ...abs(0, 0, 50, 50), background: [0, 0, 0, 1] },
        },
      ],
    });
    send(pointer("down", 10, 10), pointer("up", 10, 10));
    expect(closed).toEqual([]);
    send(pointer("down", 120, 120), pointer("up", 120, 120));
    expect([closed, clicks]).toEqual([["outside"], 0]);
    send(pointer("down", 120, 120, { button: 2 }), pointer("up", 120, 120, { button: 2 }));
    expect([closed, clicks]).toEqual([["outside", "outside"], 1]);
  });

  test("the mouse's side buttons press a node without clicking it", () => {
    const heard: string[] = [];
    const { send } = setup({
      key: "row",
      style: abs(0, 0, 100, 40),
      onPointerDown: (e) => heard.push(`down ${e.button}`),
      onClick: (e) => heard.push(`click ${e.button}`),
    });
    for (const button of [1, 3, 4]) {
      send(pointer("down", 15, 15, { button }), pointer("up", 15, 15, { button }));
    }
    expect(heard).toEqual(["down 1", "click 1", "down 3", "down 4"]);
  });

  test("a right click on a node without onRightClick goes to the nearest ancestor with one", () => {
    const menus: string[] = [];
    let clicks = 0;
    const { send } = setup({
      key: "root",
      onRightClick: () => menus.push("root"),
      children: [
        {
          key: "row",
          style: abs(0, 0, 100, 40),
          onRightClick: () => menus.push("row"),
          children: [
            { key: "box", role: "button", style: abs(10, 10, 20, 20), onClick: () => clicks++ },
          ],
        },
      ],
    });
    send(pointer("down", 15, 15, { button: 2 }), pointer("up", 15, 15, { button: 2 }));
    expect([menus, clicks]).toEqual([["row"], 0]);
  });

  test("Shift+F10 and the ContextMenu key open the context menu of the focused node, below it, as from the keyboard", () => {
    const opened: (readonly [number, number, Optional<boolean>])[] = [];
    const { surface, send } = setup({
      key: "root",
      children: [
        {
          key: "row",
          style: abs(0, 0, 100, 40),
          onRightClick: (e) => opened.push([e.x, e.y, e.keyboard]),
          children: [{ key: "box", role: "button", style: abs(10, 10, 20, 20), onClick: () => {} }],
        },
      ],
    });
    surface.focus("root/row/box");
    send(key("F10", "F10", 1), key("ContextMenu", "ContextMenu"));
    expect(opened).toEqual([
      [10, 30, true],
      [10, 30, true],
    ]);
  });

  test("the window losing focus closes overlays and lifts held keys", () => {
    const closed: string[] = [];
    const { send, surface } = setup({
      key: "root",
      children: [
        {
          key: "menu",
          portal: { layer: "overlay", onDismiss: (r) => closed.push(r) },
          style: abs(0, 0, 9, 9),
        },
      ],
    });
    send(key("w"));
    send({ kind: "focus", window: "main", focused: false });
    expect([closed, surface.state.pressedKeys.size]).toEqual([["blur"], 0]);
  });
});

describe("hover intent and tooltips", () => {
  test("a hover intent fires once the pointer has stayed for its delay; leaving first cancels it", () => {
    let fired = 0;
    const { send, frame } = setup({
      key: "root",
      children: [
        {
          key: "item",
          role: "menuitem",
          style: abs(0, 0, 50, 20),
          hoverIntent: { delay: 200, onIntent: () => fired++ },
        },
      ],
    });
    send(pointer("move", 10, 10));
    expect(frame(150)).toBe(true);
    send(pointer("move", 100, 100));
    frame(100);
    send(pointer("move", 10, 10));
    frame(199);
    expect(fired).toBe(0);
    expect(frame(1)).toBe(false);
    frame(500);
    expect(fired).toBe(1);
  });

  test("the safe triangle: heading for the open submenu, the items crossed start no timers until the pointer leaves the triangle or rests 300 ms", () => {
    const fired: string[] = [];
    const item = (k: string, y: number, safe?: string): UiNode => ({
      key: k,
      role: "menuitem",
      style: abs(0, y, 100, 20),
      hoverIntent: {
        delay: 200,
        onIntent: () => fired.push(k),
        ...(safe ? { safeTriangle: safe } : {}),
      },
    });
    const { send, frame } = setup({
      key: "root",
      children: [
        item("create", 0, "root/sub"),
        item("rename", 20),
        item("delete", 40),
        {
          key: "sub",
          portal: { layer: "overlay" },
          style: { ...abs(100, 0, 80, 100), background: [0, 0, 0, 1] },
        },
      ],
    });
    send(pointer("move", 50, 10));
    frame(250);
    expect(fired).toEqual(["create"]);
    // Diagonally down toward the submenu, over "rename".
    send(pointer("move", 70, 25));
    frame(250);
    expect(fired).toEqual(["create"]);
    // Resting there lets the triangle go; "rename" then waits its own delay.
    frame(100);
    frame(250);
    expect(fired).toEqual(["create", "rename"]);
  });

  test("inSafeTriangle holds the points between the apex and the submenu's near edge", () => {
    const sub = { x: 100, y: 0, width: 80, height: 100 };
    expect(inSafeTriangle([90, 40], [60, 30], sub)).toBe(true);
    expect(inSafeTriangle([60, 80], [60, 30], sub)).toBe(false);
  });

  test("a tooltip shows after 500 ms, after 150 ms within a second of the last closing; a press hides it until the pointer leaves", () => {
    const { send, frame, surface } = setup({
      key: "root",
      children: [
        { key: "a", role: "button", tooltip: { title: "A" }, style: abs(0, 0, 20, 20) },
        { key: "b", role: "button", tooltip: { title: "B" }, style: abs(50, 0, 20, 20) },
      ],
    });
    send(pointer("move", 5, 5));
    frame(499);
    expect(surface.state.shownTooltipId).toBeNull();
    frame(1);
    expect(surface.state.shownTooltipId).toBe("root/a");
    send(pointer("move", 55, 5));
    frame(150);
    expect(surface.state.shownTooltipId).toBe("root/b");
    send(pointer("down", 55, 5), pointer("up", 55, 5));
    expect(surface.state.shownTooltipId).toBeNull();
    send(pointer("move", 56, 5));
    frame(2000);
    expect(surface.state.shownTooltipId).toBeNull();
  });

  test("keyboard focus resting on a control shows its tooltip", () => {
    const { send, frame, surface } = setup({
      key: "root",
      children: [{ key: "a", role: "button", tooltip: { title: "A" }, style: abs(0, 0, 20, 20) }],
    });
    send(key("Tab"));
    frame(500);
    expect(surface.state.shownTooltipId).toBe("root/a");
  });

  test("a shown tooltip is the tree's tooltipView on the tooltip layer, centred 8 below its node, above it when there is no room below", () => {
    const { send, frame, tree } = setup({
      key: "root",
      children: [
        { key: "a", role: "button", tooltip: { title: "A" }, style: abs(40, 20, 20, 20) },
        { key: "b", role: "button", tooltip: { title: "B" }, style: abs(40, 170, 20, 20) },
      ],
    });
    tree.tooltipView = (tip) => ({
      key: "tip",
      role: "tooltip",
      name: tip.title,
      style: { width: 60, height: 24 },
    });
    send(pointer("move", 45, 25));
    frame(500);
    frame();
    const tip = tree.findKey("tip");
    expect(tip?.node.name).toBe("A");
    expect([tip?.layer, tip?.x, tip?.y]).toEqual(["tooltip", 20, 48]);
    send(pointer("move", 45, 175));
    frame(150);
    frame();
    expect(tree.findKey("tip")?.node.name).toBe("B");
    expect(tree.findKey("tip")?.y).toBe(170 - 8 - 24);
    send(pointer("move", 150, 100));
    frame();
    frame(1000);
    expect(tree.findKey("tip")).toBeUndefined();
  });

  test("a disabled control shows its tooltip only when the tooltip gives a reason", () => {
    const { send, frame, surface } = setup({
      key: "root",
      children: [
        {
          key: "a",
          role: "button",
          states: { disabled: true },
          tooltip: { title: "A" },
          style: abs(0, 0, 20, 20),
        },
        {
          key: "b",
          role: "button",
          states: { disabled: true },
          tooltip: { title: "B", reason: "Requires a selection" },
          style: abs(50, 0, 20, 20),
        },
      ],
    });
    send(pointer("move", 5, 5));
    frame(1000);
    expect(surface.state.shownTooltipId).toBeNull();
    send(pointer("move", 55, 5));
    frame(500);
    expect(surface.state.shownTooltipId).toBe("root/b");
  });
});

describe("text editing", () => {
  const field = (value: string, extra: object = {}): UiNode => ({
    key: "root",
    children: [
      { key: "f", textInput: { value, style: TEXT, ...extra }, style: abs(0, 0, 100, 20) },
    ],
  });
  const textOf = (s: ReturnType<typeof setup>) =>
    s.surface.displayTextFor(s.tree.findLayout("root/f") as never);

  test("a press puts the caret at the nearest grapheme boundary; a double press selects the word, a triple one everything", () => {
    const s = setup(field("foo bar"));
    // 5 px a character: x = 27 is nearest to index 5.
    s.send(pointer("down", 27, 10), pointer("up", 27, 10));
    expect([s.surface.state.caret, s.surface.state.selection]).toEqual([5, [5, 5]]);
    s.send(pointer("down", 27, 10), pointer("up", 27, 10));
    expect(s.surface.state.selection).toEqual([4, 7]);
    s.send(pointer("down", 27, 10), pointer("up", 27, 10));
    expect(s.surface.state.selection).toEqual([0, 7]);
  });

  test("dragging across the text selects; typing replaces the selection; Tab in selects everything", () => {
    const s = setup(field("hello"));
    s.send(pointer("down", 1, 10), drag(16, 10), pointer("up", 16, 10));
    expect(s.surface.state.selection).toEqual([0, 3]);
    s.send(text("J"));
    expect(textOf(s)).toBe("Jlo");
    s.surface.focus(null);
    s.send(key("Tab"));
    expect(s.surface.state.selection).toEqual([0, 3]);
  });

  test("Shift+arrows extend the selection by grapheme, Ctrl+arrows move by word, Ctrl+Backspace deletes a word, Ctrl+A selects all", () => {
    const s = setup(field("one two"));
    s.surface.focus("root/f", "pointer");
    s.send(key("ArrowLeft", "ArrowLeft", InputModifier.Control));
    expect(s.surface.state.caret).toBe(4);
    s.send(key("ArrowLeft", "ArrowLeft", InputModifier.Shift));
    expect(s.surface.state.selection).toEqual([3, 4]);
    s.send(key("End"), key("Backspace", "Backspace", InputModifier.Control));
    expect(textOf(s)).toBe("one ");
    s.send(key("a", "KeyA", InputModifier.Control));
    expect(s.surface.state.selection).toEqual([0, 4]);
  });

  test("Ctrl+Z undoes the field's own edits, joining typing within a second", () => {
    const s = setup(field(""));
    s.surface.focus("root/f", "pointer");
    s.send(text("a"), text("b"));
    s.frame(2000);
    s.send(text("c"));
    s.send(key("z", "KeyZ", InputModifier.Control));
    expect(textOf(s)).toBe("ab");
    s.send(key("z", "KeyZ", InputModifier.Control));
    expect(textOf(s)).toBe("");
    s.send(key("z", "KeyZ", InputModifier.Control | InputModifier.Shift));
    expect(textOf(s)).toBe("ab");
  });

  test("copy and paste go through the Host clipboard when it has one", async () => {
    const s = setup(field("abc"));
    let board = "";
    const host = Object.assign(s.host, {
      writeClipboard: async (t: string) => {
        board = t;
      },
      readClipboard: async () => "XY",
    });
    s.surface.focus("root/f");
    s.surface.dispatch(key("c", "KeyC", InputModifier.Control), host);
    expect(board).toBe("abc");
    s.surface.dispatch(key("v", "KeyV", InputModifier.Control), host);
    await Promise.resolve();
    await Promise.resolve();
    expect(textOf(s)).toBe("XY");
  });

  test("paste answers the Host clipboard's text, or without one what copy put on it last", async () => {
    const s = setup(field(""));
    const host = Object.assign(s.host, { readClipboard: async () => "from host" });
    s.surface.update(host);
    expect(await s.surface.paste()).toBe("from host");
    const bare = setup(field(""));
    bare.surface.copy("copied");
    expect(await bare.surface.paste()).toBe("copied");
  });

  test("copy puts a text on the Host clipboard, and without one a field's paste still gets it", () => {
    const s = setup(field(""));
    let board = "";
    const host = Object.assign(s.host, {
      writeClipboard: async (t: string) => {
        board = t;
      },
    });
    s.surface.dispatch(key("Shift", "ShiftLeft"), host);
    s.surface.copy("row one\nrow two");
    expect(board).toBe("row one\nrow two");

    const bare = setup(field(""));
    bare.surface.copy("row");
    bare.surface.focus("root/f");
    bare.send(key("v", "KeyV", InputModifier.Control));
    expect(textOf(bare)).toBe("row");
  });

  test("Esc puts back the text the field had when it took the focus and leaves the field", () => {
    const changes: string[] = [];
    const s = setup(field("keep", { onChange: (v: string) => changes.push(v) }));
    s.surface.focus("root/f", "pointer");
    s.send(text("!"), key("Escape"));
    expect([changes, s.surface.state.focusedId]).toEqual([["keep!", "keep"], null]);
  });

  test("Esc in a field with onEscape calls it in place of putting the text back, and keeps the focus", () => {
    const changes: string[] = [];
    let escaped = 0;
    const s = setup(
      field("keep", {
        onChange: (v: string) => changes.push(v),
        onEscape: () => {
          escaped++;
        },
      }),
    );
    s.surface.focus("root/f", "pointer");
    s.send(text("!"), key("Escape"));
    expect([changes, escaped, s.surface.state.focusedId]).toEqual([["keep!"], 1, "root/f"]);
  });

  test("a multi-line field takes Enter as a line break and moves between lines with Up and Down", () => {
    const s = setup(field("ab\ncd", { multiline: true }));
    s.surface.focus("root/f", "pointer");
    expect(s.surface.state.caret).toBe(5);
    s.send(key("ArrowUp"));
    expect(s.surface.state.caret).toBe(2);
    s.send(key("Home"));
    expect(s.surface.state.caret).toBe(0);
    s.send(key("End"), key("Enter"));
    expect(textOf(s)).toBe("ab\n\ncd");
  });

  test("a single-line field leaves Up, Down, Ctrl+Home and Ctrl+End to its ancestors, as a list under it takes them", () => {
    const chords: string[] = [];
    const s = setup({
      ...field("abc"),
      onKeyDown: (e: UiKeyEvent) => void chords.push(e.chord),
    });
    s.surface.focus("root/f", "pointer");
    s.send(
      key("ArrowDown"),
      key("Home", "Home", InputModifier.Control),
      key("End", "End", InputModifier.Control),
      key("Home"),
    );
    expect(chords).toEqual(["Down", "Ctrl+Home", "Ctrl+End"]);
    expect(s.surface.state.caret).toBe(0);
  });

  test("a single-line field submits on Enter and turns pasted line breaks into spaces", () => {
    const submitted: string[] = [];
    const s = setup(field("", { onSubmit: (v: string) => submitted.push(v) }));
    s.surface.focus("root/f", "pointer");
    s.send(text("a\nb"), key("Enter"));
    expect(submitted).toEqual(["a b"]);
  });

  test("the caret blinks 530 ms on and off from each edit, and rests lit after 5 s idle", () => {
    const s = setup(field("abc"));
    s.surface.focus("root/f", "pointer");
    expect(s.surface.state.caretVisible).toBe(true);
    s.frame(600);
    expect(s.surface.state.caretVisible).toBe(false);
    s.send(text("d"));
    expect(s.surface.state.caretVisible).toBe(true);
    s.frame(1100);
    expect(s.surface.state.caretVisible).toBe(true);
    expect(s.frame(3000)).toBe(true);
    expect(s.frame(1000)).toBe(false);
    expect(s.surface.state.caretVisible).toBe(true);
  });

  test("a field with selectOnFocus takes the focus with all its text selected, even from a press; the next press places the caret", () => {
    const s = setup(field("12.5", { selectOnFocus: true }));
    s.send(pointer("down", 6, 10), pointer("up", 6, 10));
    expect(s.surface.state.selection).toEqual([0, 4]);
    s.frame(1000);
    s.send(pointer("down", 6, 10), pointer("up", 6, 10));
    expect(s.surface.state.selection).toEqual([1, 1]);
  });

  test("a single-line field scrolls its text sideways to keep the caret in view", () => {
    // 5 px a character in a 20 px field: four characters show.
    const s = setup({
      key: "root",
      children: [
        { key: "f", textInput: { value: "abcdefgh", style: TEXT }, style: abs(0, 0, 20, 20) },
      ],
    });
    s.surface.focus("root/f", "pointer");
    const caretX = () => s.host.imeStates.get("main")?.rect[0];
    // The caret at the end sits at the right edge, 2 px in for its width.
    s.send(key("End"));
    expect(caretX()).toBe(18);
    s.send(key("ArrowLeft"), key("ArrowLeft"));
    expect(caretX()).toBe(8);
    // Scrolled by 22, x = 0 is 22 px into the text, nearest the boundary before 'e'.
    s.send(pointer("down", 0, 10), pointer("up", 0, 10));
    expect(s.surface.state.caret).toBe(4);
    s.send(key("Home"));
    expect(caretX()).toBe(0);
    s.send(key("End"));
    expect(caretX()).toBe(18);
  });

  test("the IME candidate box follows the caret in device pixels", () => {
    const s = setup(field("abcd"));
    s.tree.setScale(2);
    s.surface.focus("root/f", "pointer");
    s.send(key("ArrowLeft"));
    expect(s.host.imeStates.get("main")?.rect).toEqual([30, 10, 2, 20]);
  });

  const two = (a: UiNode | undefined, b = ""): UiNode => ({
    key: "root",
    children: [
      ...(a ? [a] : []),
      { key: "b", textInput: { value: b, style: TEXT }, style: abs(0, 40, 100, 20) },
    ],
  });
  const a: UiNode = { key: "a", textInput: { value: "", style: TEXT }, style: abs(0, 0, 100, 20) };
  const ime = (phase: "start" | "update" | "commit" | "cancel", t: string): HostInputEvent => ({
    kind: "ime",
    window: "main",
    phase,
    text: t,
  });
  const shownIn = (s: ReturnType<typeof setup>, id: string) =>
    s.surface.displayTextFor(s.tree.findLayout(id) as never);

  test("a field unmounted while composing takes its composition with it, and the next field types", () => {
    const s = setup(two(a));
    s.surface.focus("root/a");
    s.send(ime("start", ""), ime("update", "ni"));
    s.tree.root = two(undefined);
    s.frame();
    expect([s.surface.state.imeComposing, s.surface.state.focusedId]).toEqual([false, null]);
    expect(s.host.imeStates.get("main")).toBeNull();
    s.surface.focus("root/b");
    s.send(text("x"));
    expect(shownIn(s, "root/b")).toBe("x");
  });

  test("a focused field that stops being a text field in place takes its composition with it", () => {
    const s = setup(two(a));
    s.surface.focus("root/a");
    s.send(ime("update", "ni"));
    s.tree.root = two({ key: "a", focusable: true, style: abs(0, 0, 100, 20) });
    s.frame();
    expect([s.surface.state.imeComposing, s.surface.state.focusedId]).toEqual([false, "root/a"]);
    expect(s.host.imeStates.get("main")).toBeNull();
    s.tree.root = two(a);
    s.frame();
    s.send(text("y"));
    expect([shownIn(s, "root/a"), s.host.imeStates.get("main")?.text]).toEqual(["y", "y"]);
  });

  test("moving between fields ends the Host's composition before the next field's begins", () => {
    const s = setup(two(a, "bb"));
    const sent: unknown[] = [];
    s.host.setImeState = (_, state) => void sent.push(state?.text ?? null);
    s.surface.focus("root/a");
    s.send(ime("update", "ni"), key("Shift", "ShiftLeft"));
    sent.length = 0;
    s.surface.focus("root/b");
    expect([sent, shownIn(s, "root/a")]).toEqual([[null, "bb"], ""]);
  });

  test("a field whose onChange moves the focus on shows its start again", () => {
    const s = setup(
      two({
        key: "a",
        textInput: { value: "abcdefgh", style: TEXT, onChange: () => s.surface.focus(null) },
        style: abs(0, 0, 20, 20),
      }),
    );
    s.surface.focus("root/a");
    s.send(text("a longer text"));
    expect(s.tree.state.get("root/a", "scrollX")).toBeUndefined();
    expect(s.host.imeStates.get("main")).toBeNull();
  });

  test("the IME candidate box follows scrolling and layout, and is not sent again where it was", () => {
    const list = (top: number): UiNode => ({
      key: "root",
      children: [
        {
          key: "list",
          style: { ...abs(0, top, 100, 50), flexDirection: "column", overflow: "scroll" },
          children: [
            {
              key: "f",
              textInput: { value: "ab", style: TEXT },
              style: { height: 20, flexShrink: 0 },
            },
            { key: "rest", style: { height: 200, flexShrink: 0 } },
          ],
        },
      ],
    });
    const s = setup(list(0));
    s.frame();
    s.send(pointer("down", 50, 10), pointer("up", 50, 10));
    const y = () => s.host.imeStates.get("main")?.rect[1];
    expect(y()).toBe(5);
    s.tree.scrollTo("root/list", 0, 15);
    s.frame();
    expect(y()).toBe(-10);
    s.tree.root = list(30);
    s.frame();
    expect(y()).toBe(20);
    let sent = 0;
    s.host.setImeState = () => void sent++;
    s.frame();
    expect(sent).toBe(0);
  });

  test("what was asked for before the Surface has a Host reaches the Host it gets, once", () => {
    const tree = new UiTree(two(a), 200, 200);
    tree.layout(engine);
    const surface = new UiSurface(tree);
    surface.focus("root/a");
    surface.dispatch(pointer("move", 10, 10));
    const host = createHostInputQueue();
    const sent: string[] = [];
    const setImeState = host.setImeState?.bind(host);
    host.setImeState = (window, state) => {
      sent.push("ime");
      setImeState?.(window, state);
    };
    surface.update(host);
    surface.update(host);
    expect(host.imeStates.get("main")?.text).toBe("");
    expect(host.cursors.get("main")).toBe("text");
    expect(sent).toEqual(["ime"]);
  });

  test("a Host that refuses the clipboard leaves copy and paste to the Surface's own", async () => {
    const s = setup(two(a));
    const refuse = () => Promise.reject(new Error("The clipboard is not allowed."));
    Object.assign(s.host, { readClipboard: refuse, writeClipboard: refuse });
    s.frame();
    s.surface.copy("kept");
    expect(await s.surface.paste()).toBe("kept");
    s.surface.focus("root/a");
    s.send(key("v", "KeyV", InputModifier.Control));
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(shownIn(s, "root/a")).toBe("kept");
  });

  test("a paste that arrives after its field was left is dropped, even once the focus is back", async () => {
    const s = setup(two(a));
    let arrive = (_: string) => {};
    Object.assign(s.host, {
      readClipboard: () =>
        new Promise<string>((resolve) => {
          arrive = resolve;
        }),
    });
    s.surface.focus("root/a");
    s.send(key("v", "KeyV", InputModifier.Control));
    s.surface.focus("root/b");
    s.surface.focus("root/a");
    arrive("late");
    await Promise.resolve();
    await Promise.resolve();
    expect(shownIn(s, "root/a")).toBe("");
  });

  test("a node is told it lost the focus once, whatever its onBlur moves the focus to", () => {
    const log: string[] = [];
    const s = setup({
      key: "root",
      children: [
        {
          ...a,
          onBlur: () => {
            log.push("a");
            s.surface.focus("root/c");
          },
        },
        { key: "b", focusable: true, style: abs(0, 40, 100, 20) },
        { ...a, key: "c", onBlur: () => log.push("c") },
      ],
    });
    s.surface.focus("root/a");
    s.surface.focus("root/b");
    expect([log, s.surface.state.focusedId]).toEqual([["a", "c"], "root/b"]);
    expect(s.host.imeStates.get("main") ?? null).toBeNull();
  });
});
