import type { HostInputEvent } from "@icicle-engine/core";
import {
  builtinTheme,
  resolveDesignTokens,
  type ThemeDefinition,
  UiInteractionController,
  type UiNode,
  UiTree,
} from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { modal, popover } from "./overlays.ts";

const t = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "default",
  reduceMotion: false,
});
const box = (key: string, left: number, top: number, extra: Partial<UiNode> = {}): UiNode => ({
  key,
  role: "button",
  style: { position: "absolute", left, top, width: 40, height: 20 },
  ...extra,
});

/** A 400 x 300 window with an opener button and `overlay` over it, without text to lay out. */
function setup(overlay: UiNode) {
  const tree = new UiTree({ key: "root", children: [box("opener", 10, 10), overlay] }, 400, 300);
  const engine = {} as never;
  tree.layout(engine);
  const ctrl = new UiInteractionController("main", { now: () => 0 });
  const send = (e: Partial<HostInputEvent> & Pick<HostInputEvent, "kind">) => {
    ctrl.dispatchEvent(tree, { window: "main", ...e } as HostInputEvent, undefined as never);
    tree.layout(engine);
  };
  const press = (x: number, y: number) => {
    for (const phase of ["down", "up"] as const) {
      send({ kind: "pointer", phase, x, y, button: 0, buttons: phase === "down" ? 1 : 0 } as never);
    }
  };
  const key = (k: string) =>
    send({ kind: "key", phase: "down", key: k, code: k, repeat: false, modifiers: 0 } as never);
  return { tree, ctrl, press, key };
}

test("a popover sits below its anchor; Esc closes it reverting, a press outside keeps its edits", () => {
  const closed: boolean[] = [];
  const { tree, press, key, ctrl } = setup(
    popover(
      { t },
      {
        key: "pop",
        anchor: "root/opener",
        onClose: (revert) => closed.push(revert),
        children: [box("field", 0, 0, { style: { width: 100, height: 24 } })],
      },
    ),
  );
  expect(tree.findKey("pop")).toMatchObject({ x: 10, y: 34 });
  ctrl.focus(tree, "root/pop/field");
  key("Escape");
  press(300, 250);
  expect(closed).toEqual([true, false]);
});

test("a modal centers over a scrim; Esc cancels, Enter confirms, and the scrim closes it only when dismissable", () => {
  const log: string[] = [];
  const spec = (dismissable: boolean) =>
    modal(
      { t },
      {
        key: "modal",
        title: "Title",
        dismissable,
        onCancel: () => log.push("cancel"),
        onConfirm: () => log.push("confirm"),
        children: [box("ok", 0, 0, { style: { width: 120, height: 60 } })],
      },
    );
  const { tree, press, key, ctrl } = setup(spec(false));
  expect(tree.findKey("dialog")).toMatchObject({ x: 140, y: 120, width: 120, height: 60 });
  press(20, 20);
  press(150, 130);
  ctrl.focus(tree, "root/modal/dialog/ok");
  key("Enter");
  key("Escape");
  expect(log).toEqual(["confirm", "cancel"]);

  const open = setup(spec(true));
  log.length = 0;
  open.press(20, 20);
  open.press(150, 130);
  expect(log).toEqual(["cancel"]);
});
