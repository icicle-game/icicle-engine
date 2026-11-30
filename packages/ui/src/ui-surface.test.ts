import { createHostInputQueue, type HostInput, type HostInputEvent } from "@icicle-engine/core";
import { describe, expect, test, vi } from "vitest";
import { UiSurface } from "./ui-surface.ts";
import { type LaidOutUiNode, type UiNode, UiTree } from "./ui-tree.ts";

function dispatch(surface: UiSurface, events: readonly HostInputEvent[], host?: HostInput): void {
  for (const e of events) surface.dispatch(e, host);
}

describe("UI tree hit testing, focus, cursor, and IME interaction", () => {
  test("hit testing respects reverse paint order and overflow clip bounds", () => {
    const clicks: string[] = [];
    const root: UiNode = {
      key: "root",
      style: { width: 200, height: 200, flexDirection: "row" },
      children: [
        {
          key: "clipBox",
          style: { width: 80, height: 80, overflow: "clip" },
          children: [
            {
              key: "clippedBtn",
              role: "button",
              style: { position: "absolute", left: 60, top: 20, width: 60, height: 40 },
              onClick: () => clicks.push("clippedBtn"),
            },
          ],
        },
        {
          key: "lowZ",
          role: "button",
          style: { position: "absolute", left: 10, top: 100, width: 60, height: 40 },
          onClick: () => clicks.push("lowZ"),
        },
        {
          key: "highZ",
          role: "button",
          style: { position: "absolute", left: 30, top: 100, width: 60, height: 40 },
          onClick: () => clicks.push("highZ"),
        },
      ],
    };

    const tree = new UiTree(root, 200, 200);
    tree.layout();
    const surface = new UiSurface(tree);

    // Inside clipBox (x=70, y=30) hits clippedBtn; outside clipBox (x=95, y=30) misses!
    expect(surface.pick(70, 30)?.key).toBe("clippedBtn");
    expect(surface.pick(95, 30)).toBeUndefined();
    // Overlap of lowZ (10..70) and highZ (30..90) at x=45 hits highZ.
    expect(surface.pick(45, 115)?.key).toBe("highZ");
    expect(surface.pick(15, 115)?.key).toBe("lowZ");

    const down: HostInputEvent = {
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: 45,
      y: 115,
      button: 0,
      buttons: 1,
      modifiers: 0,
    };
    const up: HostInputEvent = { ...down, phase: "up", buttons: 0 };
    dispatch(surface, [down, up]);
    expect(clicks).toEqual(["highZ"]);
  });

  test("hover updates cursor, wheel triggers callback, and input handles caret, keys, and CJK IME", () => {
    const onChange = vi.fn();
    const onSubmit = vi.fn();
    const onWheel = vi.fn();
    const inputNode: UiNode = {
      key: "nameInput",
      role: "textbox",
      textInput: { value: "hi", onChange, onSubmit },
      style: { position: "absolute", left: 20, top: 30, width: 160, height: 32 },
    };
    const scrollPanel: UiNode = {
      key: "panel",
      interactive: true,
      style: { width: 300, height: 200 },
      onWheel,
      children: [
        inputNode,
        {
          key: "okBtn",
          role: "button",
          style: { position: "absolute", left: 20, top: 80, width: 80, height: 30 },
        },
      ],
    };

    const tree = new UiTree(scrollPanel, 300, 200);
    tree.layout();
    const shown = () => surface.displayTextFor(tree.findLayout("panel/nameInput") as LaidOutUiNode);
    const hostInput = createHostInputQueue();
    const surface = new UiSurface(tree);

    // Hover button -> cursor becomes "pointer".
    hostInput.push({
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 40,
      y: 90,
      button: 0,
      buttons: 0,
      modifiers: 0,
    });
    dispatch(surface, hostInput.drain(), hostInput);
    expect(surface.state.hoveredId).toBe("panel/okBtn");
    expect(hostInput.cursors.get("main")).toBe("pointer");

    // Wheel over panel triggers onWheel.
    dispatch(
      surface,
      [{ kind: "wheel", window: "main", x: 250, y: 150, dx: 0, dy: 24, modifiers: 0 }],
      hostInput,
    );
    expect(onWheel).toHaveBeenCalledTimes(1);

    // Click input -> cursor becomes "text", focusedId = "nameInput", IME state activated with box rect.
    dispatch(
      surface,
      [
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: 50,
          y: 45,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: 50,
          y: 45,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: 50,
          y: 45,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
      ],
      hostInput,
    );
    expect(hostInput.cursors.get("main")).toBe("text");
    expect(surface.state.focusedId).toBe("panel/nameInput");
    expect(hostInput.imeStates.get("main")).toMatchObject({
      rect: [20, 30, 160, 32],
      text: "hi",
      selection: [2, 2],
    });

    // Backspace deletes 'i', then text inserts '!' -> "h!".
    dispatch(
      surface,
      [
        {
          kind: "key",
          window: "main",
          phase: "down",
          code: "Backspace",
          key: "Backspace",
          repeat: false,
          modifiers: 0,
        },
        { kind: "text", window: "main", text: "!" },
      ],
      hostInput,
    );
    expect(shown()).toBe("h!");
    expect(surface.state.caret).toBe(2);

    // Chinese IME start -> update -> commit inserts "你好" at caret.
    dispatch(
      surface,
      [
        { kind: "ime", window: "main", phase: "start", text: "" },
        { kind: "ime", window: "main", phase: "update", text: "ni'hao", cursor: 6 },
      ],
      hostInput,
    );
    expect(surface.state.imeComposing).toBe(true);
    expect(shown()).toBe("h!ni'hao");

    dispatch(surface, [{ kind: "ime", window: "main", phase: "commit", text: "你好" }], hostInput);
    expect(surface.state.imeComposing).toBe(false);
    expect(shown()).toBe("h!你好");
    expect(surface.state.caret).toBe(4);
    expect(onChange).toHaveBeenLastCalledWith("h!你好");

    // IME cancel clears preedit without mutating text.
    dispatch(
      surface,
      [
        { kind: "ime", window: "main", phase: "start", text: "" },
        { kind: "ime", window: "main", phase: "update", text: "ce" },
        { kind: "ime", window: "main", phase: "cancel", text: "" },
      ],
      hostInput,
    );
    expect(surface.state.imeComposing).toBe(false);
    expect(shown()).toBe("h!你好");

    // Enter submits, clicking outside blurs and dismisses IME.
    dispatch(
      surface,
      [
        {
          kind: "key",
          window: "main",
          phase: "down",
          code: "Enter",
          key: "Enter",
          repeat: false,
          modifiers: 0,
        },
      ],
      hostInput,
    );
    expect(onSubmit).toHaveBeenCalledWith("h!你好");

    dispatch(
      surface,
      [
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: 260,
          y: 180,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
      ],
      hostInput,
    );
    expect(surface.state.focusedId).toBeNull();
    expect(hostInput.imeStates.get("main")).toBeNull();
  });

  test("the tooltip under the pointer is the nearest on the hover path, a disabled button's reason included, and what is painted over a node hides its tooltip", () => {
    const root: UiNode = {
      key: "root",
      style: { width: 320, height: 220 },
      children: [
        {
          key: "row",
          tooltip: { title: "位置", description: "对象空间坐标", doc: "Transform.translation" },
          style: {
            position: "absolute",
            left: 10,
            top: 10,
            width: 140,
            height: 24,
            flexDirection: "row",
          },
          children: [
            {
              key: "row-label",
              text: { content: "Position", style: { family: "ui", size: 14, lineHeight: 19 } },
              style: { width: 60, height: 24 },
            },
            {
              key: "row-dot",
              style: { width: 10, height: 10, background: [1, 1, 1, 1] },
            },
          ],
        },
        {
          key: "disabled-undo",
          role: "button",
          states: { disabled: true },
          tooltip: { title: "撤销", shortcut: "Ctrl+Z", reason: "Requires a change to undo" },
          style: { position: "absolute", left: 10, top: 50, width: 60, height: 24 },
        },
        {
          key: "covered-btn",
          role: "button",
          tooltip: { title: "被遮挡按钮" },
          style: { position: "absolute", left: 160, top: 10, width: 100, height: 40 },
        },
        {
          key: "opaque-popover",
          style: {
            position: "absolute",
            left: 150,
            top: 5,
            width: 120,
            height: 80,
            background: [0.2, 0.2, 0.2, 1],
          },
          children: [
            {
              key: "popover-opt",
              role: "button",
              tooltip: { title: "弹层选项" },
              style: { position: "absolute", left: 10, top: 45, width: 80, height: 22 },
            },
          ],
        },
      ],
    };

    const tree = new UiTree(root, 320, 220);
    tree.layout();

    const surface = new UiSurface(tree);
    const tooltipAt = (x: number, y: number) => {
      surface.dispatch({
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x,
        y,
        button: -1,
        buttons: 0,
        modifiers: 0,
      });
      return surface.state.tooltipId;
    };
    // The row's label and the dot beside it are on the row.
    expect(tooltipAt(25, 20)).toBe("root/row");
    expect(tooltipAt(74, 15)).toBe("root/row");
    expect(tooltipAt(30, 60)).toBe("root/disabled-undo");
    expect(tooltipAt(180, 20)).toBeNull();
    expect(tooltipAt(180, 60)).toBe("root/opaque-popover/popover-opt");

    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 25,
      y: 20,
      button: -1,
      buttons: 0,
      modifiers: 0,
    });
    expect(surface.state.tooltipId).toBe("root/row");
    expect(surface.state.pointerX).toBe(25);
    expect(surface.state.pointerY).toBe(20);

    // Drag move (`buttons !== 0`) clears tooltip immediately.
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 26,
      y: 20,
      button: -1,
      buttons: 1,
      modifiers: 0,
    });
    expect(surface.state.tooltipId).toBeNull();

    // Re-hover then keydown (e.g. shortcut) clears tooltip immediately.
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 25,
      y: 20,
      button: -1,
      buttons: 0,
      modifiers: 0,
    });
    expect(surface.state.tooltipId).toBe("root/row");
    surface.dispatch({
      kind: "key",
      window: "main",
      phase: "down",
      code: "KeyK",
      key: "k",
      repeat: false,
      modifiers: 2,
    });
    expect(surface.state.tooltipId).toBeNull();

    // Re-hover then window blur clears tooltip immediately.
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 25,
      y: 20,
      button: -1,
      buttons: 0,
      modifiers: 0,
    });
    expect(surface.state.tooltipId).toBe("root/row");
    surface.dispatch({ kind: "focus", window: "main", focused: false });
    expect(surface.state.tooltipId).toBeNull();

    // Re-hover then pressing pointer clears tooltip immediately.
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 25,
      y: 20,
      button: -1,
      buttons: 0,
      modifiers: 0,
    });
    expect(surface.state.tooltipId).toBe("root/row");
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: 25,
      y: 20,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    expect(surface.state.tooltipId).toBeNull();
  });

  test("a press the OS took over, such as a window move, lets go at the next move with no button held", () => {
    const events: string[] = [];
    const root: UiNode = {
      key: "root",
      style: { width: 320, height: 120 },
      children: [
        {
          key: "titlebar",
          interactive: true,
          style: { position: "absolute", left: 0, top: 0, width: 320, height: 34 },
          onPointerDown: (ev) => {
            if (ev.pressedId === ev.nodeId) events.push("startMove");
          },
          children: [
            {
              key: "close-btn",
              role: "button",
              tooltip: { title: "关闭" },
              style: { position: "absolute", right: 8, top: 5, width: 28, height: 24 },
              onClick: () => events.push("close"),
            },
          ],
        },
        {
          key: "scrubber",
          interactive: true,
          style: { position: "absolute", left: 10, top: 50, width: 80, height: 24 },
          onDrag: () => events.push("drag"),
        },
      ],
    };
    const tree = new UiTree(root, 320, 120);
    tree.layout();
    const surface = new UiSurface(tree);

    // 1. Pressing blank titlebar starts OS WM move without ever receiving pointer-up.
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: 100,
      y: 16,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    expect(events).toEqual(["startMove"]);
    expect(surface.state.capturedId).toBe("root/titlebar");
    expect(surface.state.activeId).toBe("root/titlebar");

    // Hovering and clicking Close immediately works (tooltip + click not swallowed).
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 298,
      y: 16,
      button: -1,
      buttons: 0,
      modifiers: 0,
    });
    expect(surface.state.hoveredId).toBe("root/titlebar/close-btn");
    expect(surface.state.tooltipId).toBe("root/titlebar/close-btn");
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: 298,
      y: 16,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "up",
      pointerId: 1,
      x: 298,
      y: 16,
      button: 0,
      buttons: 0,
      modifiers: 0,
    });
    expect(events).toEqual(["startMove", "close"]);

    // 2. If a drag node loses mouse-up outside the window, an unpressed move or blur clears capture.
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: 30,
      y: 60,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    expect(surface.state.capturedId).toBe("root/scrubber");
    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 298,
      y: 16,
      button: -1,
      buttons: 0,
      modifiers: 0,
    });
    expect(surface.state.capturedId).toBeNull();
    expect(surface.state.activeId).toBeNull();
    expect(surface.state.tooltipId).toBe("root/titlebar/close-btn");

    surface.dispatch({
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: 30,
      y: 60,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    expect(surface.state.capturedId).toBe("root/scrubber");
    surface.dispatch({ kind: "focus", window: "main", focused: false });
    expect(surface.state.capturedId).toBeNull();
    expect(surface.state.activeId).toBeNull();

    // 3. pressedKeys tracks held key codes across down/up and clears cleanly on blur.
    surface.dispatch({
      kind: "key",
      window: "main",
      phase: "down",
      code: "KeyW",
      key: "w",
      repeat: false,
      modifiers: 0,
    });
    expect(surface.state.pressedKeys.has("KeyW")).toBe(true);
    surface.dispatch({
      kind: "key",
      window: "main",
      phase: "up",
      code: "KeyW",
      key: "w",
      repeat: false,
      modifiers: 0,
    });
    expect(surface.state.pressedKeys.has("KeyW")).toBe(false);
    surface.dispatch({
      kind: "key",
      window: "main",
      phase: "down",
      code: "KeyD",
      key: "d",
      repeat: false,
      modifiers: 0,
    });
    surface.dispatch({ kind: "focus", window: "main", focused: false });
    expect(surface.state.pressedKeys.size).toBe(0);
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
    expect(new UiSurface(tree).pick(2, 2)).toBeUndefined();
    expect(new UiSurface(tree).pick(20, 2)?.id).toBe("root/b");
    expect(new UiSurface(tree).pick(7, 7)?.id).toBe("root/b");
  });

  test("hitSlop grows the hit area past the box on every side", () => {
    const splitter = button("split", { left: 40, width: 4, height: 100 }, { hitSlop: 2 });
    const tree = new UiTree({ children: [splitter] }, 100, 100);
    tree.layout();
    expect(new UiSurface(tree).pick(38.5, 50)?.id).toBe("root/split");
    expect(new UiSurface(tree).pick(45.5, 50)?.id).toBe("root/split");
    expect(new UiSurface(tree).pick(37, 50)).toBeUndefined();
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
    expect(new UiSurface(tree).pick(10, 10)?.id).toBe("root/under");
  });

  test("a child outside its clipping ancestor's rounded corner is not hit", () => {
    const island: UiNode = {
      key: "island",
      style: { width: 40, height: 40, overflow: "clip", radius: 20 },
      children: [button("fill")],
    };
    const tree = new UiTree({ children: [island] }, 100, 100);
    tree.layout();
    expect(new UiSurface(tree).pick(2, 2)).toBeUndefined();
    expect(new UiSurface(tree).pick(20, 20)?.id).toBe("root/island/fill");
  });

  test("a Portal fading out, and everything in it, is not hit", () => {
    let open = true;
    const tree = new UiTree(() => ({
      children: [
        button("under"),
        ...(tree.motion.presence("root/menu", open).mounted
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
    expect(new UiSurface(tree).pick(10, 10)?.id).toBe("root/menu/item");
    open = false;
    tree.invalidate();
    tree.layout();
    expect(tree.findNode("root/menu/item")).toBeDefined();
    expect(new UiSurface(tree).pick(10, 10)?.id).toBe("root/under");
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
    expect(new UiSurface(tree).pick(10, 10)?.id).toBe("root/label");
    expect(new UiSurface(tree).pick(80, 80)).toBeUndefined();
  });
});
