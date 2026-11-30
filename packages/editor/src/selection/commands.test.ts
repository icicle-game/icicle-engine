import {
  type App,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  SceneId,
  SceneInstance,
  serveInspection,
  TransformPlugin,
  tomlText,
} from "@icicle-engine/core";
import { afterEach, expect, test } from "vitest";
import { editorPlugin } from "../editor-plugin.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

const crate = tomlText({
  format: "icicle.scene@1",
  components: { "icicle.ChildOf": 1 },
  entities: [{ id: "Crate" }, { id: "Lid", components: { "icicle.ChildOf": { parent: "Crate" } } }],
});

/** An Editor App editing a `main` with Entities `a` and `b`, one without a Scene Id, and the crate Scene Instance `left`. */
async function selectionEditor() {
  const files = definePlugin({
    name: "test.files",
    build(app) {
      app.add(AssetSourceKind, memoryAssetSource("test.files", { "crate.scene.toml": crate }));
    },
  });
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin, files], mode: "edit" }),
  );
  main.world.spawn([SceneId, "a"]);
  main.world.spawn([SceneId, "b"]);
  main.world.spawn();
  const scene = main.assets.load("icicle.scene:crate.scene.toml");
  main.world.spawn([SceneId, "left"], [SceneInstance, { scene }]);
  await main.assets.settled();
  main.step(0);
  const editor = await started(
    createApp({
      plugins: [InspectionPlugin, editorPlugin({ connect: () => serveInspection(main) })],
    }),
  );
  const agent = createInspectionClient(serveInspection(editor));
  const run = (id: string, args?: object) =>
    agent.call("editor.run_command", { id, ...(args && { args: args as never }) });
  const selection = async () => (await agent.call("editor.state")).selection;
  /** An Editor frame, and the answers to what it asked main. */
  const frame = async () => {
    editor.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 0));
  };
  return { main, editor, agent, run, selection, frame };
}

test("selection.set, add and remove change the Selection by Scene Id, which editor.state gives with its Active Entity", async () => {
  const { run, selection } = await selectionEditor();
  expect(await selection()).toEqual({ entities: [], active: null });
  await run("selection.set", { entities: ["a", "b"], active: "a" });
  expect(await selection()).toEqual({ entities: ["a", "b"], active: "a" });
  await run("selection.add", { entities: ["left"] });
  expect(await selection()).toEqual({ entities: ["a", "b", "left"], active: "left" });
  await run("selection.remove", { entities: ["left", "b"] });
  expect(await selection()).toEqual({ entities: ["a"], active: "a" });
  await run("selection.set", { entities: ["a", "b"] });
  expect(await selection()).toEqual({ entities: ["a", "b"], active: "b" });
});

test("selection.all selects each Entity of main with a Scene Id outside Scene Instance subtrees; invert and none", async () => {
  const { run, selection } = await selectionEditor();
  await run("selection.all");
  expect(await selection()).toEqual({ entities: ["a", "b", "left"], active: "left" });
  await run("selection.set", { entities: ["b"] });
  await run("selection.invert");
  expect(await selection()).toEqual({ entities: ["a", "left"], active: "left" });
  await run("selection.none");
  expect(await selection()).toEqual({ entities: [], active: null });
});

test("an Entity despawned in main leaves the Selection without a word", async () => {
  const { main, agent, run, selection, frame } = await selectionEditor();
  await frame();
  await run("selection.set", { entities: ["a", "b"] });
  const mainClient = createInspectionClient(serveInspection(main));
  await mainClient.call("world.apply", { ops: [{ op: "despawn", entity: "b" }] });
  await frame();
  await frame();
  expect(await selection()).toEqual({ entities: ["a"], active: "a" });
  expect((await agent.call("editor.state")).toasts).toEqual([]);
});

test("undo brings back the Selection and its Active Entity from before the change", async () => {
  const { run, selection } = await selectionEditor();
  await run("selection.set", { entities: ["a", "b"], active: "a" });
  await run("entity.create-empty");
  expect((await selection()).entities).toHaveLength(1);
  await run("edit.undo");
  expect(await selection()).toEqual({ entities: ["a", "b"], active: "a" });
});
