// The test stands in for the Host: it builds an Edit App and serves it to the Editor's client.
import {
  type AnimationClipData,
  AnimationPlugin,
  AssetKindKind,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  encodeAnimationClip,
  type Importer,
  ImporterKind,
  type InspectionMethods,
  InspectionPlugin,
  memoryAssetSource,
  SceneAssetKind,
  schema,
  serveInspection,
  targetId,
} from "@icicle-engine/core";
import { expect, onTestFinished, test } from "vitest";
import { posePreview } from "./pose-preview.ts";

const HIPS = targetId("Hips");

/** A rig's Scene: Hips at y = 1, an Animation Target. */
const rig = {
  format: "icicle.scene@1",
  components: { "icicle.Transform": 1, "icicle.AnimationTarget": 1 },
  entities: [
    {
      id: "Hips",
      components: {
        "icicle.Transform": { translation: [0, 1, 0] },
        "icicle.AnimationTarget": { player: null, id: HIPS },
      },
    },
  ],
};

/** Moves the hips along +X, `distance` m over 2 s. */
const walk = (distance: number): AnimationClipData => ({
  channels: [
    { target: HIPS, path: "translation", times: [0, 2], values: [0, 1, 0, distance, 1, 0] },
  ],
});

/** Imports a `.rig` file to its Scene and Animation Clips Walk, Run and one that fails to load, like a glTF. */
const rigImporter: Importer = {
  id: "game.rig",
  version: 1,
  extensions: [".rig"],
  produces: ["icicle.scene", "icicle.animationClip"],
  kindOf: (name) => (name.startsWith("animation/") ? "icicle.animationClip" : "icicle.scene"),
  settings: schema.object({}),
  defaults: {},
  import: async (ctx) => ({
    scene: new TextEncoder().encode(ctx.path === "broken.rig" ? "{}" : JSON.stringify(rig)),
    "animation/Walk": encodeAnimationClip(walk(2)),
    "animation/Run": encodeAnimationClip(walk(4)),
    "animation/Broken": new Uint8Array([1, 2, 3]),
  }),
};

const WALK = "icicle.animationClip:hero.rig#animation/Walk";
const RUN = "icicle.animationClip:hero.rig#animation/Run";
const BROKEN = "icicle.animationClip:hero.rig#animation/Broken";

/** An Edit App with the Scene Instance "hero" of `hero.rig` spawned, Edit Steps running, and a client. */
async function heroApp(plugins = [AnimationPlugin]) {
  const source = memoryAssetSource("game.files", {
    "hero.rig": "rig",
    "slow.rig": "rig",
    "plain.scene.json": JSON.stringify(rig),
    "broken.rig": "rig",
  });
  const game = definePlugin({
    name: "game",
    build: (app) => void app.add(AssetSourceKind, source).add(ImporterKind, rigImporter),
  });
  const app = createApp({ plugins: [...plugins, InspectionPlugin, game], mode: "edit" });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "hero",
        components: { "icicle.SceneInstance": { scene: "icicle.scene:hero.rig#scene" } },
      },
    ],
  });
  await app.assets.settled();
  app.step(0);
  // Edit Steps every few milliseconds, as the Edit App's Driver runs them, until the test ends.
  const timer = setInterval(() => app.step(0), 5);
  onTestFinished(() => clearInterval(timer));
  const listeners = new Map<
    number,
    (result: InspectionMethods["animation.preview_state"]["result"]) => void
  >();
  const editor = createInspectionClient(
    serveInspection(app, {
      notify: (message) => {
        const { subscription, result } = JSON.parse(message).params;
        listeners.get(subscription)?.(result);
      },
    }),
  );
  return {
    app,
    client,
    preview: (connection = editor) =>
      posePreview(connection, async (entity, receive) => {
        const { subscription, result } = await editor.call("rpc.subscribe", {
          method: "animation.preview_state",
          params: { entity },
        });
        listeners.set(subscription, receive);
        receive(result as InspectionMethods["animation.preview_state"]["result"]);
        return () => {
          listeners.delete(subscription);
          void editor.call("rpc.unsubscribe", { subscription });
        };
      }),
  };
}

test("a Scene Instance's Animation Clips are those its source file imports to, in import order; another Scene's are none", async () => {
  const { preview: makePreview } = await heroApp();
  const preview = makePreview();

  await preview.target("hero", "icicle.scene:hero.rig#scene");
  expect(preview.clips.value).toEqual([WALK, RUN, BROKEN]);

  await preview.target("plain", "icicle.scene:plain.scene.json");
  expect(preview.clips.value).toEqual([]);
});

test("a selection cleared while finding its Clips does not repopulate them", async () => {
  const { preview: makePreview } = await heroApp();
  const preview = makePreview();

  const finding = preview.target("hero", "icicle.scene:hero.rig#scene");
  await preview.target(undefined);
  await finding;

  expect(preview.clips.value).toEqual([]);
});

/** The hero's Hips translation, as an agent reads it. */
const hips = async (client: Awaited<ReturnType<typeof heroApp>>["client"]) =>
  (
    await client.call("world.get_components", {
      entity: "hero/Hips",
      components: ["icicle.Transform"],
    })
  ).components["icicle.Transform"] as { translation: number[] };

test("a picked Clip shows it is loading until it is ready, then poses its start, and scrubbing poses the time asked for", async () => {
  const { client, preview: makePreview } = await heroApp();
  const preview = makePreview();
  await preview.target("hero", "icicle.scene:hero.rig#scene");

  const picking = preview.pick(RUN);
  expect(preview.status.value).toBe("Loading the Clip…");
  expect(preview.duration.value).toBeUndefined();
  await picking;
  expect(preview.status.value).toBe("");
  expect(preview.clip.value).toBe(RUN);
  expect(preview.duration.value).toBe(2);
  expect(preview.time.value).toBe(0);

  await preview.scrub(1);
  expect(preview.time.value).toBe(1);
  expect((await hips(client)).translation).toEqual([2, 1, 0]);
});

test("a Clip already ready waits for the selected Scene to load before posing it", async () => {
  const release = Promise.withResolvers<void>();
  const SlowScene = definePlugin({
    name: "game.slowScene",
    build(app) {
      app.replace(AssetKindKind, SceneAssetKind.id, {
        ...SceneAssetKind,
        async decode(bytes, ctx) {
          if (ctx.path === "slow.rig#scene") await release.promise;
          return SceneAssetKind.decode(bytes, ctx);
        },
      });
    },
  });
  const { client, preview: makePreview } = await heroApp([AnimationPlugin, SlowScene]);
  const scene = "icicle.scene:slow.rig#scene";
  const clip = "icicle.animationClip:slow.rig#animation/Walk";
  await client.call("world.apply", {
    ops: [{ op: "spawn", sceneId: "slow", components: { "icicle.SceneInstance": { scene } } }],
  });
  const preview = makePreview();
  await preview.target("slow", scene);

  const picking = preview.pick(clip);
  try {
    await expect.poll(() => preview.status.value).toBe("Waiting for the Scene…");
    expect(await client.call("asset.info", { ref: clip })).toMatchObject({ state: "ready" });
    expect(await client.call("asset.info", { ref: scene })).toMatchObject({ state: "loading" });
  } finally {
    release.resolve();
    await picking;
  }

  expect(preview.status.value).toBe("");
  expect(preview.time.value).toBe(0);
});

test("of rapid scrubs, the pose and the time shown are the last one asked for, even when an earlier reply comes later", async () => {
  const { client, preview: makePreview } = await heroApp();
  // Replies from the first and last samples wait independently of the preview state feed.
  const first = Promise.withResolvers<void>();
  const last = Promise.withResolvers<void>();
  const slow: typeof client = {
    call(method, params) {
      const answer = client.call(method, params);
      if (method !== "animation.preview") return answer;
      const { time } = params as { time: number };
      const held = time === 0.1 ? first.promise : time === 1.3 ? last.promise : undefined;
      if (held === undefined) return answer;
      return answer.then(async (result) => {
        await held;
        return result;
      });
    },
  };
  const preview = makePreview(slow);
  await preview.target("hero", "icicle.scene:hero.rig#scene");
  await preview.pick(WALK);
  const thumb: (number | undefined)[] = [];
  onTestFinished(preview.sliderTime.subscribe((time) => thumb.push(time)));

  const drags = [0.1, 0.4, 1.7, 0.9, 1.3].map((t) => preview.scrub(t));
  await Promise.all(drags.slice(1, -1));
  expect(preview.sliderTime.value).toBe(1.3);
  expect(thumb).toEqual([0, 0.1, 0.4, 1.7, 0.9, 1.3]);
  last.resolve();
  await drags.at(-1);
  first.resolve();
  await Promise.all(drags);

  expect(preview.time.value).toBeCloseTo(1.3, 6);
  expect((await hips(client)).translation[0]).toBeCloseTo(1.3, 6);
});

test("clearing, or targeting another Scene Instance, puts the pose back and forgets the Clip; a pick still loading poses nothing after", async () => {
  const { app, client, preview: makePreview } = await heroApp();
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "twin",
        components: { "icicle.SceneInstance": { scene: "icicle.scene:hero.rig#scene" } },
      },
    ],
  });
  await app.assets.settled();
  const preview = makePreview();
  const scene = "icicle.scene:hero.rig#scene";
  await preview.target("hero", scene);
  await preview.pick(WALK);
  await preview.scrub(1);
  expect((await hips(client)).translation).toEqual([1, 1, 0]);

  await preview.clear();
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
  expect([preview.clip.value, preview.duration.value, preview.time.value]).toEqual([
    undefined,
    undefined,
    undefined,
  ]);
  expect(preview.clips.value).toEqual([WALK, RUN, BROKEN]);

  await preview.pick(RUN);
  await preview.scrub(1);
  const picking = preview.pick(WALK);
  await preview.target("twin", scene);
  await picking;
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
  const twin = await client.call("world.get_components", {
    entity: "twin/Hips",
    components: ["icicle.Transform"],
  });
  expect(twin.components["icicle.Transform"]).toMatchObject({ translation: [0, 1, 0] });
  expect(preview.clip.value).toBeUndefined();
  expect(preview.status.value).toBe("");
});

test("a Clip that fails to load shows why and keeps the earlier pose, which clearing still puts back", async () => {
  const { client, preview: makePreview } = await heroApp();
  const preview = makePreview();
  await preview.target("hero", "icicle.scene:hero.rig#scene");
  await preview.pick(WALK);
  await preview.scrub(1);

  await preview.pick(BROKEN);
  expect(preview.status.value).toMatch(/^The Clip failed to load: ./);
  expect([preview.clip.value, preview.time.value, preview.duration.value]).toEqual([WALK, 1, 2]);
  expect((await hips(client)).translation).toEqual([1, 1, 0]);

  await preview.clear();
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
  expect(preview.status.value).toBe("");
});

test("an App without AnimationPlugin keeps its Scene Instance inspector working", async () => {
  const { preview: makePreview } = await heroApp([]);
  const preview = makePreview();
  await preview.target("hero", "icicle.scene:hero.rig#scene");

  expect(preview.status.value).toBe("Pose Preview is unavailable in this App.");
  await preview.pick(WALK);
  expect(preview.duration.value).toBeUndefined();
  expect(preview.supported.value).toBe(false);
  await preview.clear();
  await preview.target(undefined);
  expect(preview.status.value).toBe("");
});

test("a Clip picked while another is loading is the one posed", async () => {
  const { client, preview: makePreview } = await heroApp();
  const preview = makePreview();
  await preview.target("hero", "icicle.scene:hero.rig#scene");

  const first = preview.pick(WALK);
  await preview.pick(RUN);
  await first;
  expect([preview.clip.value, preview.time.value, preview.status.value]).toEqual([RUN, 0, ""]);
  await preview.scrub(1);
  expect((await hips(client)).translation).toEqual([2, 1, 0]);
});

test("the selected instance follows the pose, clear and reload from another Inspection client", async () => {
  const { app, client, preview: makePreview } = await heroApp();
  const agent = createInspectionClient(serveInspection(app));
  const editor = makePreview();
  const scene = "icicle.scene:hero.rig#scene";
  await editor.target("hero", scene);
  await editor.pick(WALK);
  await editor.scrub(0.5);

  await agent.call("asset.load", { ref: RUN });
  await app.assets.settled();
  app.step(0);
  await agent.call("animation.preview", { entity: "hero", clip: RUN, time: 1 });
  expect((await hips(client)).translation).toEqual([2, 1, 0]);
  expect([editor.clip.value, editor.time.value, editor.duration.value]).toEqual([RUN, 1, 2]);

  await agent.call("animation.clear_preview", {});
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
  expect([editor.clip.value, editor.time.value]).toEqual([undefined, undefined]);

  await agent.call("animation.preview", { entity: "hero", clip: RUN, time: 1 });
  const previous = await client.call("world.get_components", { entity: "hero/Hips" });
  await agent.call("asset.reload", { ref: scene });
  await app.assets.settled();
  app.step(0);
  const current = await client.call("world.get_components", { entity: "hero/Hips" });
  expect(current.entity).not.toBe(previous.entity);
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
  expect([editor.clip.value, editor.time.value]).toEqual([undefined, undefined]);
});

test("a ready Scene Asset that failed to spawn its subtree shows the instance's failure", async () => {
  const { app, client, preview: makePreview } = await heroApp();
  const scene = "icicle.scene:broken.rig#scene";
  const clip = "icicle.animationClip:broken.rig#animation/Walk";
  const { entity } = await client.call("world.spawn_entity", {
    components: { "icicle.SceneInstance": { scene } },
  });
  await app.assets.settled();
  app.step(0);
  expect(await client.call("asset.info", { ref: scene })).toMatchObject({ state: "ready" });

  const preview = makePreview();
  await preview.target(entity, scene);
  expect(preview.status.value).toContain(`Spawning Scene ${scene} failed`);
  expect(preview.ready.value).toBe(false);
  await preview.pick(clip);
  expect(preview.status.value).toContain(`Spawning Scene ${scene} failed`);
  expect(preview.time.value).toBeUndefined();
});

test("switching away from a Scene Instance leaves a different instance's external pose in place", async () => {
  const { app, client, preview: makePreview } = await heroApp();
  const scene = "icicle.scene:hero.rig#scene";
  const { entity: twin } = await client.call("world.spawn_entity", {
    sceneId: "twin",
    components: { "icicle.SceneInstance": { scene } },
  });
  app.step(0);
  const preview = makePreview();
  await preview.target("hero", scene);
  await preview.pick(WALK);

  const agent = createInspectionClient(serveInspection(app));
  await agent.call("animation.preview", { entity: twin, clip: WALK, time: 1 });
  await preview.target(twin, scene);
  expect(preview.time.value).toBe(1);
  expect((await agent.call("animation.preview_state")).updates[0]?.preview).toMatchObject({
    entity: twin,
    time: 1,
  });
});

test.each(["another client samples B", "the Editor selects C"])(
  "leaving A for B clears only A when %s while the Editor request is in flight",
  async (during) => {
    const { app, client, preview: makePreview } = await heroApp();
    const scene = "icicle.scene:hero.rig#scene";
    const { entity: a } = await client.call("world.get_components", { entity: "hero" });
    const spawn = async (sceneId: string) =>
      (
        await client.call("world.spawn_entity", {
          sceneId,
          components: { "icicle.SceneInstance": { scene } },
        })
      ).entity;
    const b = await spawn("b");
    const c = await spawn("c");
    await client.call("asset.load", { ref: WALK });
    await app.assets.settled();
    app.step(0);

    const reached = Promise.withResolvers<void>();
    const resume = Promise.withResolvers<void>();
    let held = false;
    const send = serveInspection(app);
    const preview = makePreview(
      createInspectionClient(async (message) => {
        const { method } = JSON.parse(message);
        if (
          !held &&
          (method === "animation.preview_state" || method === "animation.clear_preview_for")
        ) {
          held = true;
          // Delay the old read's reply or the conditional write's delivery.
          const read = method === "animation.preview_state" ? await send(message) : undefined;
          reached.resolve();
          await resume.promise;
          if (read !== undefined) return read;
        }
        return send(message);
      }),
    );
    await preview.target(a, scene);
    await client.call("animation.preview", { entity: a, clip: WALK, time: 1 });

    const middle = preview.target(b, scene);
    await Promise.race([reached.promise, middle]);
    try {
      if (during === "another client samples B") {
        await client.call("animation.preview", { entity: b, clip: WALK, time: 1.5 });
      } else {
        await preview.target(c, scene);
      }
    } finally {
      resume.resolve();
      await middle;
    }

    const { updates } = await client.call("animation.preview_state");
    if (during === "another client samples B") {
      expect(updates[0]?.preview).toMatchObject({ entity: b, time: 1.5 });
      expect(preview.time.value).toBe(1.5);
    } else {
      expect(updates[0]?.preview).toBeNull();
      expect((await hips(client)).translation).toEqual([0, 1, 0]);
    }
  },
);

test("an external preview lasts while the selected instance's next Scene is loading", async () => {
  const decoder = Promise.withResolvers<void>();
  const SlowScene = definePlugin({
    name: "game.slowScene",
    build(app) {
      app.replace(AssetKindKind, SceneAssetKind.id, {
        ...SceneAssetKind,
        async decode(bytes, ctx) {
          if (ctx.path === "slow.rig#scene") await decoder.promise;
          return SceneAssetKind.decode(bytes, ctx);
        },
      });
    },
  });
  const { client, preview: makePreview } = await heroApp([AnimationPlugin, SlowScene]);
  const preview = makePreview();
  const entity = (await client.call("world.get_components", { entity: "hero" })).entity;
  await preview.target(entity, "icicle.scene:hero.rig#scene");
  await preview.pick(WALK);
  await client.call("animation.preview", { entity, clip: WALK, time: 1 });

  const scene = "icicle.scene:slow.rig#scene";
  try {
    await client.call("world.mutate_components", {
      entity,
      components: { "icicle.SceneInstance": { scene } },
    });
    await preview.target(entity, scene);
    expect(preview.time.value).toBe(1);
    expect(preview.ready.value).toBe(false);
    expect((await hips(client)).translation).toEqual([1, 1, 0]);
  } finally {
    decoder.resolve();
  }
  await expect.poll(() => preview.ready.value).toBe(true);
  expect(preview.time.value).toBeUndefined();
});
