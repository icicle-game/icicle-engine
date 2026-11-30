import type { JsonObject } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { memoryRecovery, projectEditor } from "./project-editor.fixture.ts";

test("editor.state gives the Project and its start Scene, unchanged", async () => {
  const { state } = await projectEditor();
  expect(await state()).toMatchObject({
    project: { path: "/work/my-game", name: "my-game" },
    scene: { path: "assets/scenes/main.scene.toml", dirty: false },
  });
});

test("the Scene main started from with icicle editor --scene is the one the header names and Save writes", async () => {
  const { state, find, run, fileIds } = await projectEditor({
    scene: "/work/my-game/assets/scenes/other.scene.toml",
  });
  expect((await state()).scene).toEqual({ path: "assets/scenes/other.scene.toml", dirty: false });
  await find("button", "other, Scene");
  await run("entity.create-empty");
  await run("scene.save");
  expect(fileIds("assets/scenes/other.scene.toml")).toHaveLength(2);
});

test("a --scene outside the asset root leaves the header on the Project's start Scene", async () => {
  const { state } = await projectEditor({ scene: "/elsewhere/loose.scene.toml" });
  expect((await state()).scene?.path).toBe("assets/scenes/main.scene.toml");
});

test("a change made through the Editor marks the Scene changed until it is saved; undo past the save marks it again, redo back clears it", async () => {
  const { run, state, files, fileIds, agent } = await projectEditor();
  await run("entity.create-empty");
  expect((await state()).scene?.dirty).toBe(true);

  await run("scene.save");
  expect((await state()).scene?.dirty).toBe(false);
  expect(fileIds("assets/scenes/main.scene.toml")).toHaveLength(2);
  expect((await agent.call("editor.state", {})).status).toBe("Saved main");
  expect(files.held.has("assets/scenes/main.scene.toml")).toBe(true);

  await run("edit.undo");
  expect((await state()).scene?.dirty).toBe(true);
  await run("edit.redo");
  expect((await state()).scene?.dirty).toBe(false);
});

test("scene.save-as writes the Scene to another file and edits that one; scene.open loads one in place of the World with nothing to undo", async () => {
  const { run, state, fileIds, sceneIds } = await projectEditor();
  await run("entity.create-empty");
  await run("scene.save-as", { path: "assets/scenes/copy.scene.toml" });
  expect(fileIds("assets/scenes/copy.scene.toml")).toHaveLength(2);
  expect(fileIds("assets/scenes/main.scene.toml")).toEqual(["cube"]);
  expect((await state()).scene).toEqual({ path: "assets/scenes/copy.scene.toml", dirty: false });

  await run("scene.open", { path: "assets/scenes/main.scene.toml" });
  expect(await sceneIds()).toEqual(["cube"]);
  expect((await state()).scene).toEqual({ path: "assets/scenes/main.scene.toml", dirty: false });
  expect((await state()).undo.canUndo).toBe(false);
  for (const path of [
    "../outside.scene.toml",
    "/abs.scene.toml",
    "scenes\\a.scene.toml",
    "assets/scenes/.scene.toml",
    "assets/scenes/main.toml",
  ]) {
    await expect(run("scene.save-as", { path })).rejects.toMatchObject({
      kind: "editor.invalid_args",
    });
  }
});

test("scene.new empties the World as an Untitled Scene, which scene.save asks a path for; scene.revert reloads the file", async () => {
  const { run, state, sceneIds, agent } = await projectEditor();
  await run("scene.new");
  expect(await sceneIds()).toEqual([]);
  expect((await state()).scene).toEqual({ path: null, dirty: false });
  await expect(run("scene.save")).rejects.toMatchObject({ kind: "editor.command_failed" });
  expect(await agent.call("editor.run_command", { id: "scene.save", interactive: true })).toEqual({
    result: { prompted: "input" },
  });

  await run("scene.open", { path: "assets/scenes/main.scene.toml" });
  await run("entity.create-empty");
  expect(await sceneIds()).toHaveLength(2);
  await run("scene.revert");
  expect(await sceneIds()).toEqual(["cube"]);
  expect((await state()).scene?.dirty).toBe(false);
  await expect(run("scene.revert")).rejects.toMatchObject({ kind: "editor.command_disabled" });
});

test("a Scene with changes asks to save them or not before another one replaces it", async () => {
  const { run, agent, state } = await projectEditor();
  expect(await agent.call("editor.run_command", { id: "scene.new", interactive: true })).toEqual(
    {},
  );
  await run("entity.create-empty");
  expect(await agent.call("editor.run_command", { id: "scene.new", interactive: true })).toEqual({
    result: { prompted: "quick-pick" },
  });
  expect((await state()).focus.popup).toBe("quick-pick");
});

test("while the Scene has changes the recovery file holds its World, rewritten at most every 2 s; a save removes it", async () => {
  const recovery = memoryRecovery();
  const { run, frames } = await projectEditor({ recovery });
  await frames(3, 2);
  expect(recovery.text).toBeUndefined();

  await run("entity.create-empty");
  await frames(2);
  const first = JSON.parse(recovery.text as string) as { entities: unknown[] };
  expect(first.entities).toHaveLength(2);

  await run("entity.create-empty");
  await frames(2);
  expect(JSON.parse(recovery.text as string).entities).toHaveLength(2);
  await frames(2, 1);
  expect(JSON.parse(recovery.text as string).entities).toHaveLength(3);

  await run("scene.save");
  expect(recovery.text).toBeUndefined();
});

test("a recovery file a session left is offered with a Toast: restoring it loads its World as an Untitled Scene with changes; discarding deletes it", async () => {
  const kept = JSON.stringify({
    format: "icicle.scene@1",
    components: { "icicle.Transform": 1 },
    entities: [{ id: "lost", components: { "icicle.Transform": {} } }],
  });
  const recovery = memoryRecovery(kept);
  const { run, state, sceneIds, frames } = await projectEditor({ recovery });
  expect((await state()).toasts).toEqual([
    expect.objectContaining({
      kind: "info",
      text: "Unsaved changes from the last session were kept.",
      actions: ["scene.restore-recovery", "scene.discard-recovery"],
    }),
  ]);
  await run("scene.restore-recovery");
  expect(await sceneIds()).toEqual(["lost"]);
  expect((await state()).scene).toEqual({ path: null, dirty: true });
  await frames(3, 2);
  expect(recovery.text).toBe(kept);

  const other = memoryRecovery(kept);
  const second = await projectEditor({ recovery: other });
  await second.run("scene.discard-recovery");
  expect(other.text).toBeUndefined();
  expect(await second.sceneIds()).toEqual(["cube"]);
});

test("another Scene loaded during a drag cancels it, and the pointer still held drags nothing in that one", async () => {
  const h = await projectEditor();
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(4);
  const { rect } = await h.find("slider", "Position X");
  const [x, y] = [rect.x + rect.width / 2, rect.y + rect.height / 2];
  const input = async (...events: JsonObject[]) => {
    await h.agent.call("editor.input", { events: events as never });
    await h.frames(3);
  };
  await input({ kind: "pointer", phase: "down", x, y });
  await input({ kind: "pointer", phase: "move", x: x + 10, y, buttons: 1 });
  await input({ kind: "pointer", phase: "move", x: x + 60, y, dx: 50, dy: 0, buttons: 1 });
  const applied = () => h.sent.filter((m) => m.method === "world.apply").length;
  const during = applied();
  expect(during).toBeGreaterThan(0);
  await h.run("scene.open", { path: "assets/scenes/main.scene.toml" });
  // The write that takes the drag back comes before the World it is about goes.
  const methods = h.sent.map((m) => m.method);
  expect(methods.lastIndexOf("world.apply")).toBeLessThan(methods.lastIndexOf("scene.load"));
  expect(applied()).toBe(during + 1);
  await input(
    { kind: "pointer", phase: "move", x: x + 90, y, dx: 30, dy: 0, buttons: 1 },
    { kind: "pointer", phase: "up", x: x + 90, y },
  );
  expect(applied()).toBe(during + 1);
  const { scene, undo } = await h.state();
  expect([scene?.dirty, undo.depth]).toEqual([false, 0]);
  await h.run("entity.create-empty");
  expect((await h.state()).undo.depth).toBe(1);
});

test("an Undo pressed while another is under way undoes the group before, and tells of its conflict by that group's label", async () => {
  const h = await projectEditor();
  await h.run("selection.set", { entities: ["cube"] });
  await h.run("entity.duplicate");
  const [, copy] = await h.sceneIds();
  await h.run("selection.set", { entities: [] });
  await h.run("entity.create-empty");
  await h.main.call("world.despawn_entity", { entity: copy as string });
  const [first, second] = await Promise.allSettled([h.run("edit.undo"), h.run("edit.undo")]);
  expect([first.status, second.status]).toEqual(["fulfilled", "rejected"]);
  expect(await h.sceneIds()).toEqual(["cube"]);
  const { undo, toasts } = await h.state();
  expect(undo).toMatchObject({ depth: 1, undoLabel: "Duplicate" });
  expect(toasts[0]?.text).toContain("Duplicate");
});

test("Esc during a drag of a field takes back even the write under way", async () => {
  const held = Promise.withResolvers<void>();
  const h: Awaited<ReturnType<typeof projectEditor>> = await projectEditor(
    {},
    {
      "world.apply": async (params) => {
        await held.promise;
        return h.main.call("world.apply", params as never);
      },
    },
  );
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(4);
  const { rect } = await h.find("slider", "Position X");
  const [x, y] = [rect.x + rect.width / 2, rect.y + rect.height / 2];
  const input = async (...events: JsonObject[]) => {
    await h.agent.call("editor.input", { events: events as never });
    await h.frames(3);
  };
  await input({ kind: "pointer", phase: "down", x, y });
  await input({ kind: "pointer", phase: "move", x: x + 10, y, buttons: 1 });
  await input({ kind: "pointer", phase: "move", x: x + 60, y, dx: 50, dy: 0, buttons: 1 });
  await input({ kind: "key", key: "Escape" });
  held.resolve();
  await h.frames(4);
  const { components } = await h.main.call("world.get_components", { entity: "cube" });
  expect(components["icicle.Transform"]).toMatchObject({ translation: [0, 0, 0] });
  expect((await h.state()).undo.depth).toBe(0);
});

test("Open Scene lists the Project's own Scenes, with the open one highlighted", async () => {
  const h = await projectEditor({}, {}, 1600, { assets: { "@game/level.scene.toml": "" } });
  await h.agent.call("editor.run_command", { id: "scene.open", interactive: true });
  await h.frames();
  const listed = (await h.nodes()).filter(
    (n) => n.role === "listitem" && n.id.startsWith("shell/palette/"),
  );
  expect(listed.map((n) => n.name)).toEqual(["main, Scene", "other, Scene"]);
});

test("the open Scene is followed where its file moves: the header names it, and Save writes it there", async () => {
  const id = 'id = "mane1aaaaa"\nformat = "icicle.scene@1"\nentities = []\n';
  const h = await projectEditor({}, {}, 1600, { assets: { "assets/scenes/main.scene.toml": id } });
  await h.frames(20);
  expect((await h.state()).scene?.path).toBe("assets/scenes/main.scene.toml");
  await h.run("assets.move", { paths: ["assets/scenes/main.scene.toml"], folder: "assets/levels" });
  await h.run("assets.rename", { path: "assets/levels/main.scene.toml", name: "first" });
  await h.frames(4);
  expect((await h.state()).scene).toEqual({ path: "assets/levels/first.scene.toml", dirty: false });
  await h.find("button", "first, Scene");
  await h.run("scene.save");
  expect(h.fileIds("assets/levels/first.scene.toml")).toEqual(["cube"]);
});

test("Save Scene As asks for a path without an ending and writes a Scene file there", async () => {
  const h = await projectEditor();
  await h.agent.call("editor.run_command", { id: "scene.save-as", interactive: true });
  await h.frames();
  expect(h.tree.findNode("shell/palette/box/input/field")?.textInput?.value).toBe(
    "assets/scenes/main",
  );
  await h.agent.call("editor.input", {
    events: [
      { kind: "key", key: "a", code: "KeyA", modifiers: 2 },
      { kind: "text", text: "assets/levels/second" },
      { kind: "key", key: "Enter" },
    ],
  });
  await h.frames(6);
  expect((await h.state()).scene?.path).toBe("assets/levels/second.scene.toml");
  expect(h.fileIds("assets/levels/second.scene.toml")).toEqual(["cube"]);
});

test("of two Scenes with one name the header tells the folder too, and its Tooltip the path", async () => {
  const other = { "assets/levels/main.scene.toml": "" };
  const h = await projectEditor({}, {}, 1600, { assets: other });
  await h.frames(20);
  await h.find("button", "main · assets/scenes, Scene");
  expect(h.tree.findKey("scene")?.node.tooltip?.data).toContain("assets/scenes/main.scene.toml");
});
