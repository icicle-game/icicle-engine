// The test stands in for the Host: it builds an App with files in memory and serves it.
import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { expect, test, vi } from "vitest";
import { recoveryPath, sceneFile } from "./scene-file.ts";

async function setup() {
  const files = new Map<string, Uint8Array>();
  const host = {
    sharedMemory: false,
    threads: false,
    canBlock: true,
    coreBudget: 1,
    files: {
      read: async (path: string) =>
        files.get(path) ?? Promise.reject(new Error(`No file "${path}".`)),
      write: async (path: string, bytes: Uint8Array) => void files.set(path, bytes),
      list: async () => [...files.keys()],
    },
  };
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin], host });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "crate",
  });
  await client.call("scene.save", { path: "assets/main.iscene" });
  const moveTo = (x: number) =>
    client.call("world.mutate_components", {
      entity: "crate",
      components: { "icicle.Transform": { translation: [x, 0, 0] } },
    });
  const hash = async () => (await client.call("world.hash")).hash;
  return { client, files, moveTo, hash };
}

test("the Scene is unsaved after a change, and saved again once saved or changed back", async () => {
  const { client, files, moveTo } = await setup();
  const scene = await sceneFile(client, "assets/main.iscene");
  expect(scene.unsaved()).toBe(false);

  await moveTo(3);
  await scene.changed();
  expect(scene.unsaved()).toBe(true);
  await moveTo(0);
  await scene.changed();
  expect(scene.unsaved()).toBe(false);

  await moveTo(3);
  await scene.changed();
  files.clear();
  await scene.save();
  expect(scene.unsaved()).toBe(false);
  expect(files.has("assets/main.iscene")).toBe(true);
});

test("a new Scene is empty and has no file until saved as one; opening a file replaces the World", async () => {
  const { client, moveTo, hash } = await setup();
  await moveTo(3);
  await client.call("scene.save", { path: "assets/other.iscene" });
  const other = await hash();
  const scene = await sceneFile(client, "assets/main.iscene");

  await scene.create();
  expect(scene.path()).toBeUndefined();
  expect((await client.call("world.query", { with: [] })).total).toBe(0);
  await expect(scene.save()).rejects.toThrow();
  await scene.save("assets/new.iscene");
  expect(scene.path()).toBe("assets/new.iscene");

  await scene.open("assets/other.iscene");
  expect(scene.path()).toBe("assets/other.iscene");
  expect(scene.unsaved()).toBe(false);
  expect(await hash()).toBe(other);
});

test("a change saves the Scene's recovery Scene once changes pause; a World recovered from it is unsaved", async () => {
  const { client, files, moveTo } = await setup();
  const scene = await sceneFile(client, "assets/main.iscene", { recoveryDelay: 10 });
  await moveTo(3);
  await scene.changed();
  expect(recoveryPath("assets/main.iscene")).toBe(".icicle/editor/recovery/main.iscene");
  await vi.waitFor(() => expect(files.has(recoveryPath("assets/main.iscene"))).toBe(true));

  const recovered = await sceneFile(client, "assets/main.iscene", { recovered: true });
  expect(recovered.unsaved()).toBe(true);
  expect(recovered.path()).toBe("assets/main.iscene");
  expect(recoveryPath(undefined)).toBe(".icicle/editor/recovery/untitled.iscene");
});

test("reads of the Change Feed that leave the World Hash as it was, like a Step rewriting derived Components, do not put off the recovery save", async () => {
  const { client, files, moveTo } = await setup();
  const scene = await sceneFile(client, "assets/main.iscene", { recoveryDelay: 50 });
  await moveTo(3);
  await scene.changed();
  for (let i = 0; i < 20; i++) {
    await new Promise((resolve) => setTimeout(resolve, 10));
    await scene.changed();
  }
  expect(files.has(recoveryPath("assets/main.iscene"))).toBe(true);
});
