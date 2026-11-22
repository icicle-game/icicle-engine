// The test stands in for the Host: it builds an App and serves it to the Editor's client.
import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { undoStack } from "./undo-stack.ts";

async function setup() {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const editor = createInspectionClient(serveInspection(app));
  const agent = createInspectionClient(serveInspection(app));
  await agent.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "crate",
  });
  const hash = async () => (await agent.call("world.hash")).hash;
  const x = async () =>
    (
      (await agent.call("world.get_components", { entity: "crate" })).components[
        "icicle.Transform"
      ] as { translation: number[] }
    ).translation[0];
  return { history: undoStack(editor), agent, hash, x };
}

const moveTo = (x: number) =>
  [
    {
      op: "mutate",
      entity: "crate",
      components: { "icicle.Transform": { translation: [x, 0, 0] } },
    },
  ] as const;

test("the writes of one gesture make one Undo Group that one undo takes back and one redo replays", async () => {
  const { history, hash, x } = await setup();
  const before = await hash();
  const drag = {};
  for (let frame = 1; frame <= 30; frame++) await history.apply(moveTo(frame), drag);
  const after = await hash();

  await history.undo();
  expect(await hash()).toBe(before);
  expect(history.undoable.value).toBe(false);

  await history.redo();
  expect(await x()).toBe(30);
  expect(await hash()).toBe(after);
});

test("undoing a write another client has since changed asks first; forcing it restores the value anyway", async () => {
  const { history, agent, x } = await setup();
  await history.apply(moveTo(5));
  await agent.call("world.mutate_components", {
    entity: "crate",
    components: { "icicle.Transform": { translation: [7, 0, 0] } },
  });

  await history.undo();
  expect(history.conflict.value).toBe("crate's icicle.Transform was changed by another client.");
  expect(await x()).toBe(7);

  await history.resolve("force");
  expect(history.conflict.value).toBeUndefined();
  expect(await x()).toBe(0);
  expect(history.redoable.value).toBe(true);
});

test("discarding a step that meets a conflict drops it and undoes the one before", async () => {
  const { history, agent, x } = await setup();
  await agent.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "shelf",
  });
  await history.apply(moveTo(5));
  await history.apply([
    { op: "insert", entity: "crate", components: { "icicle.ChildOf": { parent: "shelf" } } },
  ]);
  await agent.call("world.remove_components", { entity: "crate", components: ["icicle.ChildOf"] });

  await history.undo();
  expect(history.conflict.value).toBe("crate's icicle.ChildOf was changed by another client.");

  await history.resolve("discard");
  expect(history.conflict.value).toBeUndefined();
  expect(await x()).toBe(0);
  expect(history.undoable.value).toBe(false);
});

test("a spawn undone and redone comes back under its Scene Id", async () => {
  const { history, agent } = await setup();
  await history.apply([{ op: "spawn", components: { "icicle.Transform": {} }, sceneId: "lamp" }]);
  await history.undo();
  await expect(agent.call("world.get_components", { entity: "lamp" })).rejects.toThrow();
  await history.redo();
  expect((await agent.call("world.get_components", { entity: "lamp" })).sceneId).toBe("lamp");
});
