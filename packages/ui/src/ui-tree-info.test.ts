import { expect, test } from "vitest";
import { UiInteractionController } from "./interaction.ts";
import { type UiNode, UiTree } from "./ui-tree.ts";
import { describeUiTree } from "./ui-tree-info.ts";

const TEXT = { family: "ui", size: 10, lineHeight: 10 } as const;
const shell: UiNode = {
  key: "shell",
  style: { width: 200, height: 100 },
  children: [
    {
      key: "layout",
      style: { flexDirection: "row" },
      children: [
        {
          key: "save",
          role: "button",
          name: "Save",
          style: { width: 40, height: 20 },
          states: { disabled: true },
        },
        {
          key: "tree",
          role: "tree",
          style: { width: 60, height: 40 },
          children: [
            {
              key: "cube",
              role: "treeitem",
              states: { selected: true, expanded: true },
              onClick: () => {},
              style: { width: 60, height: 20 },
              children: [{ key: "label", text: { content: "Cube", style: TEXT } }],
            },
          ],
        },
      ],
    },
    {
      key: "menu",
      portal: { layer: "overlay" },
      role: "menu",
      style: { left: 10, top: 10, width: 30, height: 30 },
    },
  ],
};

test("the description lists the nodes with a role, a name, content or input, folding layout boxes into their parent, Portals after", () => {
  const tree = new UiTree(shell, 200, 100);
  tree.layout();
  const nodes = describeUiTree(tree, undefined) ?? [];
  expect(nodes.map((n) => [n.id, n.role, n.layer])).toEqual([
    ["shell/layout/save", "button", "base"],
    ["shell/layout/tree", "tree", "base"],
    ["shell/menu", "menu", "overlay"],
  ]);
  expect(nodes[0]).toMatchObject({
    name: "Save",
    rect: { x: 0, y: 0, width: 40, height: 20 },
    states: ["disabled"],
  });
  expect(nodes[1]?.children?.[0]).toMatchObject({
    id: "shell/layout/tree/cube",
    states: ["selected", "expanded"],
    children: [{ id: "shell/layout/tree/cube/label", role: "group", name: "Cube" }],
  });
});

test("a node with a tooltip lists what it says", () => {
  const tooltip = { title: "Close Tab", shortcut: "Ctrl+W", description: "Close the panel" };
  const tree = new UiTree(
    { key: "close", role: "button", tooltip, style: { width: 16, height: 16 } },
    100,
    100,
  );
  tree.layout();
  expect(describeUiTree(tree, undefined)?.[0]).toMatchObject({ name: "Close Tab", tooltip });
});

test("root and depth narrow the description; an unknown root is null", () => {
  const tree = new UiTree(shell, 200, 100);
  tree.layout();
  const [treeNode] = describeUiTree(tree, undefined, { root: "shell/layout/tree", depth: 1 }) ?? [];
  expect(treeNode?.children?.map((c) => [c.id, c.children])).toEqual([
    ["shell/layout/tree/cube", undefined],
  ]);
  expect(describeUiTree(tree, undefined, { root: "shell/nope" })).toBeNull();
});

test("states carry the interaction: hovered along the path, pressed, focused and focusVisible", () => {
  const tree = new UiTree(shell, 200, 100);
  tree.layout();
  const ctrl = new UiInteractionController();
  ctrl.dispatchEvent(tree, {
    kind: "pointer",
    window: "main",
    phase: "down",
    pointerId: 1,
    x: 70,
    y: 5,
    button: 0,
    buttons: 1,
    modifiers: 0,
  });
  const cube = describeUiTree(tree, ctrl, { root: "shell/layout/tree/cube", depth: 0 })?.[0];
  expect(cube?.states).toEqual(["hovered", "pressed", "focused", "selected", "expanded"]);
  ctrl.dispatchEvent(tree, {
    kind: "key",
    window: "main",
    phase: "down",
    code: "Tab",
    key: "Tab",
    repeat: false,
    modifiers: 0,
  });
  const again = describeUiTree(tree, ctrl, { root: "shell/layout/tree/cube", depth: 0 })?.[0];
  expect(again?.states).toContain("focusVisible");
});
