// The test stands in for the Host: it builds an App with files in memory and serves it.
import {
  AssetKindKind,
  AssetSourceKind,
  asset,
  ComponentKind,
  component,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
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

const Label = component("game.Label", 1, { text: asset("game.text") });
const Texts = definePlugin({
  name: "game.texts",
  build: (app) =>
    void app
      .add(AssetKindKind, { id: "game.text", decode: (bytes) => new TextDecoder().decode(bytes) })
      .add(AssetSourceKind, memoryAssetSource("game.files", { "models/a.txt": "a" }))
      .add(ComponentKind, Label),
});

test("a Scene with no unsaved change stays saved as the files it refers to move; one with changes stays unsaved", async () => {
  const app = createApp({ plugins: [InspectionPlugin, Texts] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.spawn_entity", {
    components: { "game.Label": { text: "game.text:models/a.txt" } },
  });
  const scene = await sceneFile(client, "main.iscene");
  const hash = async () => (await client.call("world.hash")).hash;
  const before = await hash();

  const { moved } = await client.call("asset.move", { from: "models", to: "props" });
  // The World refers to the file at its new path now.
  expect(await hash()).not.toBe(before);
  await scene.changed();
  await scene.moved(moved, false);
  expect(scene.unsaved()).toBe(false);

  await client.call("world.spawn_entity", { components: {} });
  await scene.changed();
  const back = await client.call("asset.move", { from: "props", to: "models" });
  await scene.changed();
  await scene.moved(back.moved, scene.unsaved());
  expect(scene.unsaved()).toBe(true);
});

test("the open Scene file moved, alone or with its folder, is saved to its new path", async () => {
  const { client, files } = await setup();
  const scene = await sceneFile(client, "assets/main.iscene");
  await scene.moved([{ from: "assets/main.iscene", to: "assets/hall.iscene" }], false);
  expect(scene.path()).toBe("assets/hall.iscene");
  await scene.moved([{ from: "assets/other.iscene", to: "x/other.iscene" }], false);
  expect(scene.path()).toBe("assets/hall.iscene");
  await scene.save();
  expect(files.has("assets/hall.iscene")).toBe(true);
});

test("flush writes a pending recovery Scene at once, waits for one already writing, and does nothing with none pending", async () => {
  const { client, files, moveTo } = await setup();
  const scene = await sceneFile(client, "assets/main.iscene", { recoveryDelay: 60_000 });

  await scene.flush();
  expect(files.has(recoveryPath("assets/main.iscene"))).toBe(false);

  await moveTo(3);
  await scene.changed();
  expect(files.has(recoveryPath("assets/main.iscene"))).toBe(false);
  await scene.flush();
  expect(files.has(recoveryPath("assets/main.iscene"))).toBe(true);

  // An in-flight recovery write from the timer is waited on by flush.
  const writeGate = Promise.withResolvers<void>();
  let holdNext = false;
  const origCall = client.call.bind(client);
  const delayedClient = {
    ...client,
    call: (async (method: string, params?: unknown) => {
      if (method === "scene.save" && holdNext) {
        holdNext = false;
        await writeGate.promise;
      }
      return origCall(method as never, params as never);
    }) as typeof client.call,
  };
  files.delete(recoveryPath("assets/main.iscene"));
  const active = await sceneFile(delayedClient, "assets/main.iscene", { recoveryDelay: 10 });
  await moveTo(5);
  holdNext = true;
  await active.changed();
  await new Promise((resolve) => setTimeout(resolve, 25));
  let flushed = false;
  const flushing = active.flush().then(() => {
    flushed = true;
  });
  await Promise.resolve();
  expect(flushed).toBe(false);
  writeGate.resolve();
  await flushing;
  expect(flushed).toBe(true);
  expect(files.has(recoveryPath("assets/main.iscene"))).toBe(true);
});
