// The test stands in for the Host: it builds an App with VRM roots and serves it to the Editor's client.
import {
  type AppMode,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type InspectionClient,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  VrmPlugin,
} from "@icicle-engine/core";
import { expect, onTestFinished, test } from "vitest";
import type { Session } from "./app-sessions.ts";
import { expressions } from "./expressions.ts";
import { undoStack } from "./undo-stack.ts";

/** happy (index 0) binds Morph 1; blink (10) binds Morph 2; surprised (4) is binary. */
const faceVrm = JSON.stringify({
  VRMC_vrm: {
    specVersion: "1.0",
    humanoid: { humanBones: { head: { node: 0 } } },
    expressions: {
      preset: {
        happy: { morphTargetBinds: [{ node: 0, index: 1, weight: 0.8 }] },
        blink: { morphTargetBinds: [{ node: 0, index: 2, weight: 1 }] },
        surprised: { isBinary: true, morphTargetBinds: [{ node: 0, index: 3, weight: 1 }] },
      },
    },
  },
  nodes: ["Face"],
});

const faceScene = {
  format: "icicle.scene@1",
  components: { "icicle.Transform": 1 },
  entities: [{ id: "Face", components: { "icicle.Transform": {} } }],
};

/**
 * An App with the VRM root "face" spawned and Steps running, the Editor's Session on it, and the
 * `vrm.preview_expressions` calls the Editor made, each answered only once `answer` is called.
 */
async function faceApp(mode: AppMode) {
  const source = memoryAssetSource("game.files", {
    "face.vrm": faceVrm,
    "face.scene.json": JSON.stringify(faceScene),
  });
  const game = definePlugin({
    name: "game",
    build: (app) => void app.add(AssetSourceKind, source),
  });
  const app = createApp({ plugins: [VrmPlugin, InspectionPlugin, game], mode });
  await app.start();
  const listeners = new Map<number, (result: unknown) => void>();
  const client = createInspectionClient(
    serveInspection(app, {
      notify: (message) => {
        const { subscription, result } = JSON.parse(message).params;
        listeners.get(subscription)?.(result);
      },
    }),
  );
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "face",
        components: {
          "icicle.SceneInstance": { scene: "icicle.scene:face.scene.json" },
          "icicle.vrm.Model": { vrm: "icicle.vrm:face.vrm" },
        },
      },
    ],
  });
  await app.assets.settled();
  app.step(0);
  const timer = setInterval(() => app.step(0), 5);
  onTestFinished(() => clearInterval(timer));
  const previews: { weights: unknown; answer: () => void }[] = [];
  const editor = {
    call: async (method: string, params?: object) => {
      if (method === "vrm.preview_expressions") {
        const { promise, resolve } = Promise.withResolvers<void>();
        previews.push({ weights: (params as { weights: unknown }).weights, answer: resolve });
        await promise;
      }
      return client.call(method as "app.info", params as never);
    },
  } as InspectionClient;
  const session = {
    client: editor,
    subscribe: async (method, listener, params) => {
      const { subscription, result } = await client.call("rpc.subscribe", { method, params });
      listeners.set(subscription, listener as (result: unknown) => void);
      (listener as (result: unknown) => void)(result);
      return () => listeners.delete(subscription);
    },
    undo: undoStack(client),
    report: (e: Error) => {
      throw e;
    },
  } as Pick<Session, "client" | "subscribe" | "undo" | "report">;
  return { client, session, previews };
}

test("in Edit Mode a slide previews every Expression set above 0, one call in flight, the latest sent after it", async () => {
  const { previews, session } = await faceApp("edit");
  const e = expressions(session, "face", { play: false });
  await expect.poll(() => e.state()?.expressions.length).toBeGreaterThan(0);

  void e.set("happy", 0.25);
  void e.set("happy", 0.5);
  void e.set("blink", 0.75);
  void e.set("happy", 0);
  void e.set("surprised", 1);
  expect(previews.map((p) => p.weights)).toEqual([[{ name: "happy", weight: 0.25 }]]);

  previews[0]?.answer();
  await expect.poll(() => previews.length).toBe(2);
  expect(previews[1]?.weights).toEqual([
    { name: "surprised", weight: 1 },
    { name: "blink", weight: 0.75 },
  ]);
  previews[1]?.answer();
  await expect
    .poll(() =>
      e
        .state()
        ?.expressions.filter((x) => x.input > 0)
        .map((x) => [x.name, x.input]),
    )
    .toEqual([
      ["surprised", 1],
      ["blink", 0.75],
    ]);
  expect(previews).toHaveLength(2);
});

test("in Edit Mode, Zero All ends the Expression layer with an empty list", async () => {
  const { previews, session } = await faceApp("edit");
  const e = expressions(session, "face", { play: false });
  await expect.poll(() => e.state()?.expressions.length).toBeGreaterThan(0);
  const setting = e.set("happy", 1);
  previews[0]?.answer();
  await setting;

  const zeroing = e.zero();
  previews[1]?.answer();
  await zeroing;
  expect(previews.map((p) => p.weights)).toEqual([[{ name: "happy", weight: 1 }], []]);
  await expect.poll(() => e.state()?.expressions.every((x) => x.input === 0)).toBe(true);
});

test("in Play Mode a slide writes all 128 weights of icicle.vrm.Expressions, this one changed, as an undoable edit; Zero All writes 128 zeros", async () => {
  const { client, session, previews } = await faceApp("play");
  const weights = async () =>
    (
      (await client.call("world.get_components", { entity: "face" })).components[
        "icicle.vrm.Expressions"
      ] as { weights: number[] }
    ).weights;
  const blinkAt = 10;
  await client.call("world.mutate_components", {
    entity: "face",
    components: {
      "icicle.vrm.Expressions": { weights: Array.from({ length: 128 }, (_, i) => (i ? 0 : 0.5)) },
    },
  });
  const e = expressions(session, "face", { play: true });
  await expect.poll(() => e.state()?.expressions[0]?.input).toBe(0.5);

  await e.set("blink", 0.75);
  const after = await weights();
  expect(after).toHaveLength(128);
  expect(after.map((w, i) => (i === blinkAt ? 0 : w))).toEqual(
    Array.from({ length: 128 }, (_, i) => (i ? 0 : 0.5)),
  );
  expect(after[blinkAt]).toBe(0.75);
  expect(previews).toEqual([]);

  await session.undo.undo();
  expect((await weights())[blinkAt]).toBe(0);

  await e.zero();
  expect(await weights()).toEqual(Array.from({ length: 128 }, () => 0));
});
