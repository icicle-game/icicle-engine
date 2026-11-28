import { createHostInputQueue, type HostInputEvent } from "@icicle-engine/core";
import { describe, expect, test, vi } from "vitest";
import { UiInteractionController } from "./interaction.ts";
import { type UiNode, UiTree } from "./ui-tree.ts";

describe("UI tree hit testing, focus, cursor, and IME interaction", () => {
  test("hit testing respects zIndex reverse paint order and overflow clip bounds", () => {
    const clicks: string[] = [];
    const root: UiNode = {
      id: "root",
      kind: "box",
      style: { width: 200, height: 200, flexDirection: "row" },
      children: [
        {
          id: "clipBox",
          kind: "box",
          style: { width: 80, height: 80, overflow: "clip" },
          children: [
            {
              id: "clippedBtn",
              kind: "button",
              style: { position: "absolute", left: 60, top: 20, width: 60, height: 40 },
              onClick: () => clicks.push("clippedBtn"),
            },
          ],
        },
        {
          id: "lowZ",
          kind: "button",
          style: { position: "absolute", left: 10, top: 100, width: 60, height: 40, zIndex: 1 },
          onClick: () => clicks.push("lowZ"),
        },
        {
          id: "highZ",
          kind: "button",
          style: { position: "absolute", left: 30, top: 100, width: 60, height: 40, zIndex: 10 },
          onClick: () => clicks.push("highZ"),
        },
      ],
    };

    const tree = new UiTree(root, 200, 200);
    tree.layout();

    // Inside clipBox (x=70, y=30) hits clippedBtn; outside clipBox (x=95, y=30) misses!
    expect(tree.hitTest(70, 30)?.node.id).toBe("clippedBtn");
    expect(tree.hitTest(95, 30)).toBeUndefined();
    // Overlap of lowZ (10..70) and highZ (30..90) at x=45 hits highZ.
    expect(tree.hitTest(45, 115)?.node.id).toBe("highZ");
    expect(tree.hitTest(15, 115)?.node.id).toBe("lowZ");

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
    ctrl.processEvents(tree, [down, up]);
    expect(clicks).toEqual(["highZ"]);
  });

  test("hover updates cursor, wheel triggers callback, and input handles caret, keys, and CJK IME", () => {
    const onChange = vi.fn();
    const onSubmit = vi.fn();
    const onWheel = vi.fn();
    const inputNode: UiNode = {
      id: "nameInput",
      kind: "input",
      text: "hi",
      style: { position: "absolute", left: 20, top: 30, width: 160, height: 32 },
      onChange,
      onSubmit,
    };
    const scrollPanel: UiNode = {
      id: "panel",
      kind: "box",
      interactive: true,
      style: { width: 300, height: 200 },
      onWheel,
      children: [
        inputNode,
        {
          id: "okBtn",
          kind: "button",
          style: { position: "absolute", left: 20, top: 80, width: 80, height: 30 },
        },
      ],
    };

    const tree = new UiTree(scrollPanel, 300, 200);
    tree.layout();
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
    ctrl.processEvents(tree, hostInput.drain(), hostInput);
    expect(ctrl.state.hoveredId).toBe("okBtn");
    expect(hostInput.cursors.get("main")).toBe("pointer");

    // Wheel over panel triggers onWheel.
    ctrl.processEvents(
      tree,
      [{ kind: "wheel", window: "main", x: 250, y: 150, dx: 0, dy: 24, modifiers: 0 }],
      hostInput,
    );
    expect(onWheel).toHaveBeenCalledTimes(1);

    // Click input -> cursor becomes "text", focusedId = "nameInput", IME state activated with box rect.
    ctrl.processEvents(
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
    expect(ctrl.state.focusedId).toBe("nameInput");
    expect(hostInput.imeStates.get("main")).toMatchObject({
      rect: [20, 30, 160, 32],
      text: "hi",
      selection: [2, 2],
    });

    // Backspace deletes 'i', then text inserts '!' -> "h!".
    ctrl.processEvents(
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
    expect(inputNode.text).toBe("h!");
    expect(ctrl.state.caret).toBe(2);

    // Chinese IME start -> update -> commit inserts "你好" at caret.
    ctrl.processEvents(
      tree,
      [
        { kind: "ime", window: "main", phase: "start", text: "" },
        { kind: "ime", window: "main", phase: "update", text: "ni'hao", cursor: 6 },
      ],
      hostInput,
    );
    expect(ctrl.state.imeComposing).toBe(true);
    expect(ctrl.displayTextFor(inputNode)).toBe("h!ni'hao");

    ctrl.processEvents(
      tree,
      [{ kind: "ime", window: "main", phase: "commit", text: "你好" }],
      hostInput,
    );
    expect(ctrl.state.imeComposing).toBe(false);
    expect(inputNode.text).toBe("h!你好");
    expect(ctrl.state.caret).toBe(4);
    expect(onChange).toHaveBeenLastCalledWith("h!你好");

    // IME cancel clears preedit without mutating text.
    ctrl.processEvents(
      tree,
      [
        { kind: "ime", window: "main", phase: "start", text: "" },
        { kind: "ime", window: "main", phase: "update", text: "ce" },
        { kind: "ime", window: "main", phase: "cancel", text: "" },
      ],
      hostInput,
    );
    expect(ctrl.state.imeComposing).toBe(false);
    expect(inputNode.text).toBe("h!你好");

    // Enter submits, clicking outside blurs and dismisses IME.
    ctrl.processEvents(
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

    ctrl.processEvents(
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
});
