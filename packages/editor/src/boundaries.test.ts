import type { UiNode } from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { PANELS, type PanelId } from "./panels.ts";
import { type ProjectEditor, projectEditor } from "./project-editor.fixture.ts";

/** What Panel `id` shows, as built last. */
const shown = (h: ProjectEditor, id: PanelId): UiNode => {
  const node = h.tree.findKey(`body-${id}`)?.node.children?.[0];
  if (!node) throw new Error(`The Panel "${id}" does not show.`);
  return node;
};

/** The Panels of the Default Layout that `change` builds again. */
async function builtBy(h: ProjectEditor, change: () => Promise<unknown>): Promise<PanelId[]> {
  const ids = ["hierarchy", "viewport", "inspector", "assets"] as const;
  const before = ids.map((id) => shown(h, id));
  await change();
  await h.frames(6);
  return ids.filter((id, i) => shown(h, id) !== before[i]);
}

test("what only one Panel shows builds no other: a hovered row, a view, a Component's value", async () => {
  const h = await projectEditor();
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(6);
  const { x, y } = (await h.find("treeitem", "cube")).rect;
  const move = (to: number) =>
    h.agent.call("editor.input", {
      events: [{ kind: "pointer", phase: "move", x: x + 20, y: to }],
    });
  await move(y + 60);
  await h.frames(6);
  expect(await builtBy(h, () => move(y + 8))).toEqual(["hierarchy"]);
  expect(await builtBy(h, () => h.run("assets.toggle-view"))).toEqual(["assets"]);
  const edit = () =>
    h.main.call("world.apply", {
      ops: [
        {
          op: "mutate",
          entity: "cube",
          components: { "icicle.Transform": { translation: [1, 2, 3] } },
        },
      ],
    });
  expect(await builtBy(h, edit)).toEqual(["inspector"]);
});

test("what is around the Panels and over them builds no Panel", async () => {
  const h = await projectEditor();
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(6);
  expect(await builtBy(h, () => h.run("settings.open"))).toEqual([]);
  await h.run("palette.open");
  await h.frames(6);
  const type = () => h.agent.call("editor.input", { events: [{ kind: "text", text: "undo" }] });
  expect(await builtBy(h, type)).toEqual([]);
  expect((await h.nodes()).some((n) => n.name === "Edit: Undo")).toBe(true);
});

test.each(PANELS.map((p) => p.id))(
  "the Panel %s is built again by each input that Panels share",
  async (id) => {
    const h = await projectEditor();
    const focus = async () => {
      await h.run(`panel.focus.${id}`);
      await h.frames(6);
    };
    await focus();
    const changes: readonly (readonly [string, object])[] = [
      ["selection.set", { entities: ["cube"] }],
      ["view.theme", { theme: "basalt" }],
      ["view.density", { density: "compact" }],
      ["view.language", { language: "zh-CN" }],
      ["entity.create-empty", {}],
      ["play.toggle", {}],
      ["play.toggle", {}],
    ];
    for (const [command, args] of changes) {
      const before = shown(h, id);
      await h.run(command, args as never);
      await h.frames(6);
      // Play may bring Game to the front of its group.
      await focus();
      expect(shown(h, id), command).not.toBe(before);
    }
  },
);

test("a Panel that takes or loses the focus, or whose island changes size, is built again", async () => {
  const h = await projectEditor();
  await h.run("panel.focus.hierarchy");
  await h.frames(6);
  expect(await builtBy(h, () => h.run("panel.focus.assets"))).toEqual(["hierarchy", "assets"]);
  const drag = (from: { x: number; y: number }, dx: number, dy: number) =>
    h.agent.call("editor.input", {
      events: [
        { kind: "pointer", phase: "down", ...from },
        { kind: "pointer", phase: "move", x: from.x + dx, y: from.y + dy, dx, dy, buttons: 1 },
        { kind: "pointer", phase: "up", x: from.x + dx, y: from.y + dy },
      ],
    });
  const { x, y, width, height } = (await h.find("group", "Viewport")).rect;
  const left = { x: x - 4, y: y + height / 2 };
  expect(await builtBy(h, () => drag(left, 40, 0))).toEqual(["hierarchy", "viewport", "assets"]);
  const under = { x: x + width / 2, y: y + height + 4 };
  expect(await builtBy(h, () => drag(under, 0, -40))).toEqual(["viewport", "assets"]);
});

test("a Theme draft builds every Panel", async () => {
  const h = await projectEditor();
  await h.run("panel.focus.theme-editor");
  await h.frames(6);
  const { rect } = await h.find("radio", "Light");
  const press = { x: rect.x + rect.width / 2, y: rect.y + rect.height / 2 };
  const hierarchy = shown(h, "hierarchy");
  await h.agent.call("editor.input", {
    events: [
      { kind: "pointer", phase: "down", ...press },
      { kind: "pointer", phase: "up", ...press },
    ],
  });
  await h.frames(6);
  expect(shown(h, "hierarchy")).not.toBe(hierarchy);
});
