import { expect, test } from "vitest";
import { memoryRecovery, projectEditor } from "./project-editor.fixture.ts";

test("editor.state gives the Project and its start Scene, unchanged", async () => {
  const { state } = await projectEditor();
  expect(await state()).toMatchObject({
    project: { path: "/work/my-game", name: "my-game" },
    scene: { path: "scenes/main.iscene", dirty: false },
  });
});

test("the Scene main started from with icicle editor --scene is the one the header names and Save writes", async () => {
  const { state, find, run, fileIds } = await projectEditor({
    scene: "/work/my-game/assets/scenes/other.iscene",
  });
  expect((await state()).scene).toEqual({ path: "scenes/other.iscene", dirty: false });
  await find("button", "other.iscene");
  await run("entity.create-empty");
  await run("scene.save");
  expect(fileIds("assets/scenes/other.iscene")).toHaveLength(2);
});

test("a --scene outside the asset root leaves the header on the Project's start Scene", async () => {
  const { state } = await projectEditor({ scene: "/elsewhere/loose.iscene" });
  expect((await state()).scene?.path).toBe("scenes/main.iscene");
});

test("a change made through the Editor marks the Scene changed until it is saved; undo past the save marks it again, redo back clears it", async () => {
  const { run, state, files, fileIds, agent } = await projectEditor();
  await run("entity.create-empty");
  expect((await state()).scene?.dirty).toBe(true);

  await run("scene.save");
  expect((await state()).scene?.dirty).toBe(false);
  expect(fileIds("assets/scenes/main.iscene")).toHaveLength(2);
  expect((await agent.call("editor.state", {})).status).toBe("Saved main.iscene");
  expect(files.held.has("assets/scenes/main.iscene")).toBe(true);

  await run("edit.undo");
  expect((await state()).scene?.dirty).toBe(true);
  await run("edit.redo");
  expect((await state()).scene?.dirty).toBe(false);
});

test("scene.save-as writes the Scene to another file and edits that one; scene.open loads one in place of the World with nothing to undo", async () => {
  const { run, state, fileIds, sceneIds } = await projectEditor();
  await run("entity.create-empty");
  await run("scene.save-as", { path: "scenes/copy.iscene" });
  expect(fileIds("assets/scenes/copy.iscene")).toHaveLength(2);
  expect(fileIds("assets/scenes/main.iscene")).toEqual(["cube"]);
  expect((await state()).scene).toEqual({ path: "scenes/copy.iscene", dirty: false });

  await run("scene.open", { path: "scenes/main.iscene" });
  expect(await sceneIds()).toEqual(["cube"]);
  expect((await state()).scene).toEqual({ path: "scenes/main.iscene", dirty: false });
  expect((await state()).undo.canUndo).toBe(false);
  await expect(run("scene.save-as", { path: "../outside.iscene" })).rejects.toMatchObject({
    kind: "editor.invalid_args",
  });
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

  await run("scene.open", { path: "scenes/main.iscene" });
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
