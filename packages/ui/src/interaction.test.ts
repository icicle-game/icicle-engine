import { createHostInputQueue, type HostInput, type HostInputEvent } from "@icicle-engine/core";
import { describe, expect, test, vi } from "vitest";
import { UiInteractionController } from "./interaction.ts";
import { type LaidOutUiNode, type UiNode, UiTree } from "./ui-tree.ts";

function dispatch(
  ctrl: UiInteractionController,
  tree: UiTree,
  events: readonly HostInputEvent[],
  host?: HostInput,
): void {
  for (const e of events) ctrl.dispatchEvent(tree, e, host);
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

    // Inside clipBox (x=70, y=30) hits clippedBtn; outside clipBox (x=95, y=30) misses!
    expect(tree.hitTest(70, 30)?.key).toBe("clippedBtn");
    expect(tree.hitTest(95, 30)).toBeUndefined();
    // Overlap of lowZ (10..70) and highZ (30..90) at x=45 hits highZ.
    expect(tree.hitTest(45, 115)?.key).toBe("highZ");
    expect(tree.hitTest(15, 115)?.key).toBe("lowZ");

    const ctrl = new UiInteractionController("main");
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
    dispatch(ctrl, tree, [down, up]);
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
    const shown = () =>
      ctrl.displayTextFor(tree, tree.findLayout("panel/nameInput") as LaidOutUiNode);
    const hostInput = createHostInputQueue();
    const ctrl = new UiInteractionController("main");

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
    dispatch(ctrl, tree, hostInput.drain(), hostInput);
    expect(ctrl.state.hoveredId).toBe("panel/okBtn");
    expect(hostInput.cursors.get("main")).toBe("pointer");

    // Wheel over panel triggers onWheel.
    dispatch(
      ctrl,
      tree,
      [{ kind: "wheel", window: "main", x: 250, y: 150, dx: 0, dy: 24, modifiers: 0 }],
      hostInput,
    );
    expect(onWheel).toHaveBeenCalledTimes(1);

    // Click input -> cursor becomes "text", focusedId = "nameInput", IME state activated with box rect.
    dispatch(
      ctrl,
      tree,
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
    expect(ctrl.state.focusedId).toBe("panel/nameInput");
    expect(hostInput.imeStates.get("main")).toMatchObject({
      rect: [20, 30, 160, 32],
      text: "hi",
      selection: [2, 2],
    });

    // Backspace deletes 'i', then text inserts '!' -> "h!".
    dispatch(
      ctrl,
      tree,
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
    expect(ctrl.state.caret).toBe(2);

    // Chinese IME start -> update -> commit inserts "你好" at caret.
    dispatch(
      ctrl,
      tree,
      [
        { kind: "ime", window: "main", phase: "start", text: "" },
        { kind: "ime", window: "main", phase: "update", text: "ni'hao", cursor: 6 },
      ],
      hostInput,
    );
    expect(ctrl.state.imeComposing).toBe(true);
    expect(shown()).toBe("h!ni'hao");

    dispatch(
      ctrl,
      tree,
      [{ kind: "ime", window: "main", phase: "commit", text: "你好" }],
      hostInput,
    );
    expect(ctrl.state.imeComposing).toBe(false);
    expect(shown()).toBe("h!你好");
    expect(ctrl.state.caret).toBe(4);
    expect(onChange).toHaveBeenLastCalledWith("h!你好");

    // IME cancel clears preedit without mutating text.
    dispatch(
      ctrl,
      tree,
      [
        { kind: "ime", window: "main", phase: "start", text: "" },
        { kind: "ime", window: "main", phase: "update", text: "ce" },
        { kind: "ime", window: "main", phase: "cancel", text: "" },
      ],
      hostInput,
    );
    expect(ctrl.state.imeComposing).toBe(false);
    expect(shown()).toBe("h!你好");

    // Enter submits, clicking outside blurs and dismisses IME.
    dispatch(
      ctrl,
      tree,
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
      ctrl,
      tree,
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
    expect(ctrl.state.focusedId).toBeNull();
    expect(hostInput.imeStates.get("main")).toBeNull();
  });

  test("hitTestTooltip resolves ancestor tooltips, disabled buttons, and non-interactive labels while blocking fall-through behind opaque overlays", () => {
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
        {
          key: "floating-tooltip",
          interactive: false,
          style: {
            position: "absolute",
            left: 10,
            top: 10,
            width: 100,
            height: 24,
            background: [0.15, 0.15, 0.15, 1],
          },
          children: [
            {
              key: "floating-tooltip-text",
              text: { content: "Tooltip", style: { family: "ui", size: 14, lineHeight: 19 } },
              style: { width: 80, height: 16 },
            },
          ],
        },
      ],
    };

    const tree = new UiTree(root, 320, 220);
    tree.layout();

    // Non-interactive label & inner opaque dot resolve up to ancestor `row` tooltip,
    // even when an `interactive: false` floating tooltip overlay sits above it (zero self-occlusion flicker!).
    expect(tree.hitTestTooltip(25, 20)?.key).toBe("row");
    expect(tree.hitTestTooltip(74, 15)?.key).toBe("row");
    // A disabled button that says why still exposes its tooltip on hover.
    expect(tree.hitTestTooltip(30, 60)?.key).toBe("disabled-undo");
    // Opaque popover blocks tooltip fall-through to `covered-btn` behind it.
    expect(tree.hitTestTooltip(180, 20)).toBeUndefined();
    // Interactive option inside popover resolves its own tooltip.
    expect(tree.hitTestTooltip(180, 60)?.key).toBe("popover-opt");

    const ctrl = new UiInteractionController("main");
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.tooltipId).toBe("root/row");
    expect(ctrl.state.pointerX).toBe(25);
    expect(ctrl.state.pointerY).toBe(20);

    // Drag move (`buttons !== 0`) clears tooltip immediately.
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.tooltipId).toBeNull();

    // Re-hover then keydown (e.g. shortcut) clears tooltip immediately.
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.tooltipId).toBe("root/row");
    ctrl.dispatchEvent(tree, {
      kind: "key",
      window: "main",
      phase: "down",
      code: "KeyK",
      key: "k",
      repeat: false,
      modifiers: 2,
    });
    expect(ctrl.state.tooltipId).toBeNull();

    // Re-hover then window blur clears tooltip immediately.
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.tooltipId).toBe("root/row");
    ctrl.dispatchEvent(tree, { kind: "focus", window: "main", focused: false });
    expect(ctrl.state.tooltipId).toBeNull();

    // Re-hover then pressing pointer clears tooltip immediately.
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.tooltipId).toBe("root/row");
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.tooltipId).toBeNull();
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
    const ctrl = new UiInteractionController("main");

    // 1. Pressing blank titlebar starts OS WM move without ever receiving pointer-up.
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.capturedId).toBe("root/titlebar");
    expect(ctrl.state.activeId).toBe("root/titlebar");

    // Hovering and clicking Close immediately works (tooltip + click not swallowed).
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.hoveredId).toBe("root/titlebar/close-btn");
    expect(ctrl.state.tooltipId).toBe("root/titlebar/close-btn");
    ctrl.dispatchEvent(tree, {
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
    ctrl.dispatchEvent(tree, {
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
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.capturedId).toBe("root/scrubber");
    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.capturedId).toBeNull();
    expect(ctrl.state.activeId).toBeNull();
    expect(ctrl.state.tooltipId).toBe("root/titlebar/close-btn");

    ctrl.dispatchEvent(tree, {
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
    expect(ctrl.state.capturedId).toBe("root/scrubber");
    ctrl.dispatchEvent(tree, { kind: "focus", window: "main", focused: false });
    expect(ctrl.state.capturedId).toBeNull();
    expect(ctrl.state.activeId).toBeNull();

    // 3. pressedKeys tracks held key codes across down/up and clears cleanly on blur.
    ctrl.dispatchEvent(tree, {
      kind: "key",
      window: "main",
      phase: "down",
      code: "KeyW",
      key: "w",
      repeat: false,
      modifiers: 0,
    });
    expect(ctrl.state.pressedKeys.has("KeyW")).toBe(true);
    ctrl.dispatchEvent(tree, {
      kind: "key",
      window: "main",
      phase: "up",
      code: "KeyW",
      key: "w",
      repeat: false,
      modifiers: 0,
    });
    expect(ctrl.state.pressedKeys.has("KeyW")).toBe(false);
    ctrl.dispatchEvent(tree, {
      kind: "key",
      window: "main",
      phase: "down",
      code: "KeyD",
      key: "d",
      repeat: false,
      modifiers: 0,
    });
    ctrl.dispatchEvent(tree, { kind: "focus", window: "main", focused: false });
    expect(ctrl.state.pressedKeys.size).toBe(0);
  });
});
