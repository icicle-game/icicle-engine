import { defineComponent, definePlugin, fixedString, InputModifier } from "@icicle-engine/core";
import { UiRuntime } from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { projectEditor } from "../project-editor.fixture.ts";

const { Alt: ALT, Control: CTRL, Shift: SHIFT } = InputModifier;

/**
 * An Editor of a Scene with the roots `cube` at the origin, `a`, `b`, `c` and `d` 2, 4, 6 and 8 m
 * along +X, and `lid` and `hinge` under `b`, 1 and 2 m up from it.
 */
async function entityEditor(options: Parameters<typeof projectEditor>[3] = {}) {
  const h = await projectEditor({}, {}, 1600, options);
  const spawn = (sceneId: string, translation: number[], parent?: string) => ({
    op: "spawn" as const,
    sceneId,
    components: {
      "icicle.Transform": { translation },
      ...(parent !== undefined && { "icicle.ChildOf": { parent } }),
    },
  });
  await h.main.call("world.apply", {
    ops: [
      ...["a", "b", "c", "d"].map((id, i) => spawn(id, [2 * (i + 1), 0, 0])),
      spawn("lid", [0, 1, 0], "b"),
      spawn("hinge", [0, 2, 0], "b"),
    ],
  });
  h.app.step(0);
  await h.frames(4);
  /** The Scene Ids under `parent`, or the roots', in Hierarchy order. */
  const children = async (parent?: string): Promise<string[]> => {
    const { order } = await h.main.call("world.hierarchy");
    const read = await Promise.all(
      order.map((entity) => h.main.call("world.get_components", { entity })),
    );
    const at = read.find((r) => r.sceneId === parent)?.entity;
    return read
      .filter(
        (r) =>
          (r.components["icicle.ChildOf"] as { parent: number } | undefined)?.parent ===
          (parent === undefined ? undefined : at),
      )
      .map((r) => r.sceneId ?? "");
  };
  const select = (...entities: string[]) => h.run("selection.set", { entities });
  const worldOf = async (entity: string) => {
    h.app.step(0);
    const { components } = await h.main.call("world.get_components", { entity });
    const { matrix } = components["icicle.GlobalTransform"] as { matrix: number[] };
    return [matrix[3], matrix[7], matrix[11]];
  };
  const key = async (name: string, code: string, modifiers: number, dt = 1 / 60) => {
    await h.agent.call("editor.input", {
      events: [
        { kind: "key", key: name, code, modifiers },
        { kind: "key", phase: "up", key: name, code, modifiers },
      ],
    });
    await h.frames(4, dt);
  };
  const command = async (id: string) =>
    (await h.agent.call("editor.commands")).find((c) => c.id === id);
  /** The clipboard's text. */
  const paste = () =>
    (h.editor.world.resource(UiRuntime) as UiRuntime).windowSurface("main")?.paste();
  return { ...h, paste, children, select, worldOf, key, command };
}

test("Copy notes the selected Entities' Scene Ids and puts them on the clipboard; Paste copies them under the Active Entity's parent where they stand, as one Undo Group", async () => {
  const h = await entityEditor();
  expect((await h.command("entity.paste"))?.disabledReason).toBe("Requires a copied entity");
  await h.select("hinge", "b", "a");
  await h.run("panel.focus.hierarchy");
  await h.frames(4);
  await h.key("c", "KeyC", CTRL);
  // `hinge` comes with `b`, which it is under.
  expect(await h.paste()).toBe("a\nb");
  expect((await h.state()).status).toBe("Copied 2 entities");

  await h.select("lid");
  await h.key("v", "KeyV", CTRL);
  expect(await h.children("b")).toEqual(["lid", "hinge", "a-1", "b-1"]);
  expect((await h.state()).selection.entities).toEqual(["a-1", "b-1"]);
  expect(await h.worldOf("a-1")).toEqual([2, 0, 0]);
  expect(await h.children("b-1")).toEqual(["lid-1", "hinge-1"]);
  await h.run("edit.undo");
  expect(await h.children("b")).toEqual(["lid", "hinge"]);
  expect(await h.children()).toEqual(["cube", "a", "b", "c", "d"]);

  await h.run("selection.none");
  await h.run("entity.paste");
  expect(await h.children()).toEqual(["cube", "a", "b", "c", "d", "a-1", "b-1"]);
});

test("Paste as Child copies under the Active Entity, and an Entity gone since it was copied is left out", async () => {
  const h = await entityEditor();
  await h.select("a", "c");
  await h.run("entity.copy");
  await h.main.call("world.despawn_entity", { entity: "a" });
  await h.frames(4);
  await h.select("b");
  await h.run("entity.paste-as-child");
  expect(await h.children("b")).toEqual(["lid", "hinge", "c-1"]);
  expect(await h.worldOf("c-1")).toEqual([6, 0, 0]);
  await h.main.call("world.despawn_entity", { entity: "c" });
  await h.frames(4);
  await expect(h.run("entity.paste")).rejects.toMatchObject({ kind: "editor.command_failed" });
});

test("Copy Scene ID puts the selected Entities' Scene Ids on the clipboard and leaves what Paste pastes", async () => {
  const h = await entityEditor();
  await h.select("a");
  await h.run("entity.copy");
  await h.select("c", "d");
  expect(await h.run("entity.copy-scene-id")).toEqual({ result: { text: "c\nd" } });
  expect(await h.paste()).toBe("c\nd");
  await h.run("entity.paste");
  expect(await h.children()).toEqual(["cube", "a", "b", "c", "d", "a-1"]);
});

test("Group puts a parent amid the selected Entities, in the first one's place, and they stay where they are", async () => {
  const h = await entityEditor();
  await h.select("b", "d", "lid");
  const { result } = (await h.run("entity.group")) as { result: { sceneId: string } };
  expect(await h.children()).toEqual(["cube", "a", result.sceneId, "c"]);
  expect(await h.children(result.sceneId)).toEqual(["b", "d"]);
  expect(await h.worldOf(result.sceneId)).toEqual([6, 0, 0]);
  expect(await h.worldOf("b")).toEqual([4, 0, 0]);
  expect(await h.worldOf("d")).toEqual([8, 0, 0]);
  expect((await h.state()).selection.entities).toEqual([result.sceneId]);
  await h.run("edit.undo");
  expect(await h.children()).toEqual(["cube", "a", "b", "c", "d"]);

  await h.select("lid", "hinge");
  const inner = (await h.run("entity.group")) as { result: { sceneId: string } };
  expect(await h.children("b")).toEqual([inner.result.sceneId]);
  expect(await h.worldOf(inner.result.sceneId)).toEqual([4, 1.5, 0]);

  // Of two parents, it is a root.
  await h.select("a", "lid");
  const root = (await h.run("entity.group")) as { result: { sceneId: string } };
  expect(await h.children()).toEqual(["cube", "b", "c", "d", root.result.sceneId]);
});

test("Group stands in the middle of the box the Entities draw", async () => {
  const h = await projectEditor(
    {},
    { "render.bounds": () => ({ min: [0, 0, -4], max: [2, 6, 0] }) },
  );
  await h.run("selection.set", { entities: ["cube"] });
  const { result } = (await h.run("entity.group")) as { result: { sceneId: string } };
  const { components } = await h.main.call("world.get_components", { entity: result.sceneId });
  expect(components["icicle.Transform"]).toMatchObject({ translation: [1, 3, -2] });
});

test("Move Up and Move Down shift the selected Entities one place among their siblings, and stop at the ends", async () => {
  const h = await entityEditor();
  await h.select("b", "c", "hinge");
  await h.run("entity.move-up");
  expect(await h.children()).toEqual(["cube", "b", "c", "a", "d"]);
  await h.select("c", "a");
  await h.run("entity.move-down");
  expect(await h.children()).toEqual(["cube", "b", "d", "c", "a"]);
  await h.run("entity.move-down");
  expect(await h.children()).toEqual(["cube", "b", "d", "c", "a"]);
  await h.select("hinge");
  await h.run("entity.move-up");
  expect(await h.children("b")).toEqual(["hinge", "lid"]);
  expect(await h.worldOf("hinge")).toEqual([4, 2, 0]);
});

test("Alt+Down pressed again within half a second goes on in the same Undo Group; a later press or another Selection starts one", async () => {
  const h = await entityEditor();
  await h.select("a");
  await h.run("panel.focus.hierarchy");
  await h.frames(4);
  const down = (dt?: number) => h.key("ArrowDown", "ArrowDown", ALT, dt);
  await down();
  await down();
  expect(await h.children()).toEqual(["cube", "b", "c", "a", "d"]);
  expect((await h.state()).undo.depth).toBe(1);
  await h.frames(1, 1);
  await down();
  expect((await h.state()).undo.depth).toBe(2);
  await h.select("b");
  await down();
  expect((await h.state()).undo.depth).toBe(3);
  await h.run("edit.undo");
  await h.run("edit.undo");
  await h.run("edit.undo");
  expect(await h.children()).toEqual(["cube", "a", "b", "c", "d"]);
});

test("Unparent makes the selected Entities roots where they stand", async () => {
  const h = await entityEditor();
  await h.select("lid", "a");
  await h.run("entity.unparent");
  expect(await h.children()).toEqual(["cube", "a", "b", "c", "d", "lid"]);
  expect(await h.worldOf("lid")).toEqual([4, 1, 0]);
});

test("Shift+A in the Viewport opens the Create menu at the pointer, and what it makes stands at the point under it", async () => {
  const h = await entityEditor();
  const viewport = await h.find("image", "Viewport");
  const x = Math.round(viewport.rect.x + viewport.rect.width / 4);
  const y = Math.round(viewport.rect.y + viewport.rect.height / 4);
  await h.run("panel.focus.viewport");
  await h.agent.call("editor.input", { events: [{ kind: "pointer", phase: "move", x, y }] });
  await h.frames(4);
  await h.key("A", "KeyA", SHIFT);
  await h.frames(4);
  const items = (await h.nodes()).filter((n) => n.role === "menuitem");
  expect(items.map((n) => n.name)).toEqual(["Create Empty Entity", "Create Child Entity"]);
  expect((await h.nodes()).find((n) => n.role === "menu")?.rect).toMatchObject({ x: x, y: y + 2 });
  await h.click(await h.find("menuitem", "Create Empty Entity"));
  const [id] = (await h.state()).selection.entities;
  expect(await h.children()).toContain(id);
});

test("with no pointer in the window, the Create menu opens in the middle of the picture, or of the window when no picture shows", async () => {
  const h = await entityEditor();
  const { x, y, width, height } = (await h.find("image", "Viewport")).rect;
  /** Where the Create menu opens once the pointer was cancelled. */
  const opened = async () => {
    await h.agent.call("editor.input", {
      events: [{ kind: "pointer", phase: "cancel", x: 10, y: 10 }],
    });
    await h.frames(4);
    await h.run("entity.add-menu");
    await h.frames(4);
    const rect = (await h.nodes()).find((n) => n.role === "menu")?.rect;
    await h.key("Escape", "Escape", 0);
    return rect && [rect.x, rect.y];
  };
  expect(await opened()).toEqual([x + width / 2, y + height / 2 + 2]);
  await h.run("panel.focus.game");
  await h.frames(4);
  expect(await opened()).toEqual([800, 452]);
});

const Camera = defineComponent("icicle.Camera", { path: fixedString(64) });

test("Create offers the kinds of Entity the Game's Components make, and entity.create makes one at a point", async () => {
  const h = await entityEditor({
    plugins: [definePlugin({ name: "icicle.camera", register: [Camera] })],
  });
  await h.run("menu.open", { path: ["entity", "create"] });
  await h.frames(4);
  const items = (await h.nodes()).filter((n) => n.role === "menuitem").map((n) => n.name);
  expect(items.slice(items.indexOf("Create Empty Entity"))).toEqual([
    "Create Empty Entity",
    "Create Child Entity",
    "Camera",
  ]);
  const made = await h.run("entity.create", { component: "icicle.Camera", at: [1, 2, 3] });
  const { sceneId } = (made as { result: { sceneId: string } }).result;
  const { components } = await h.main.call("world.get_components", { entity: sceneId });
  expect(components).toMatchObject({
    "icicle.Transform": { translation: [1, 2, 3] },
    "icicle.Camera": { path: "icicle.forwardPlus" },
  });
});
