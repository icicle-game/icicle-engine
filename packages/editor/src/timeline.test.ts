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
  type Optional,
  SceneAssetKind,
  schema,
  serveInspection,
  targetId,
} from "@icicle-engine/core";
import { expect, onTestFinished, test, vi } from "vitest";
import type { TreeEntity } from "./entity-tree.ts";
import { type FrameRequest, frameOf, summaryOf, timeline, timelineTarget } from "./timeline.ts";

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
    "plain.iscene": JSON.stringify(rig),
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
    preview: (connection = editor, options?: { frame?: FrameRequest }) =>
      timeline(
        connection,
        async (entity, receive) => {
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
        },
        options,
      ),
  };
}

test("a Scene Instance's Animation Clips are those its source file imports to, in import order; another Scene's are none", async () => {
  const { preview: makePreview } = await heroApp();
  const preview = makePreview();

  await preview.target("hero", "icicle.scene:hero.rig#scene");
  expect(preview.clips()).toEqual([WALK, RUN, BROKEN]);

  await preview.target("plain", "icicle.scene:plain.iscene");
  expect(preview.clips()).toEqual([]);
});

test("a selection cleared while finding its Clips does not repopulate them", async () => {
  const { preview: makePreview } = await heroApp();
  const preview = makePreview();

  const finding = preview.target("hero", "icicle.scene:hero.rig#scene");
  await preview.target(undefined);
  await finding;

  expect(preview.clips()).toEqual([]);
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
  expect(preview.status()).toEqual({ kind: "loading" });
  expect(preview.duration()).toBeUndefined();
  await picking;
  expect(preview.status()).toBeUndefined();
  expect(preview.clip()).toBe(RUN);
  expect(preview.duration()).toBe(2);
  expect(preview.time()).toBe(0);

  await preview.scrub(1);
  expect(preview.time()).toBe(1);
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
    await expect.poll(() => preview.status()).toEqual({ kind: "waitingForScene" });
    expect(await client.call("asset.info", { ref: clip })).toMatchObject({ state: "ready" });
    expect(await client.call("asset.info", { ref: scene })).toMatchObject({ state: "loading" });
  } finally {
    release.resolve();
    await picking;
  }

  expect(preview.status()).toBeUndefined();
  expect(preview.time()).toBe(0);
});

test("of rapid scrubs, one is sampled at a time and the next is the last asked for; the pose and the time shown end on it", async () => {
  const { client, preview: makePreview } = await heroApp();
  // The first sample's reply waits independently of the preview state feed.
  const first = Promise.withResolvers<void>();
  const sampled: number[] = [];
  const slow: typeof client = {
    call(method, params) {
      const answer = client.call(method, params);
      if (method !== "animation.preview") return answer;
      const { time } = params as { time: number };
      sampled.push(time);
      if (time !== 0.1) return answer;
      return answer.then(async (result) => {
        await first.promise;
        return result;
      });
    },
  };
  const preview = makePreview(slow);
  await preview.target("hero", "icicle.scene:hero.rig#scene");
  await preview.pick(WALK);
  expect(preview.sliderTime()).toBe(0);
  sampled.length = 0;

  const drags = [0.1, 0.4, 1.7, 0.9, 1.3].map((t) => {
    const drag = preview.scrub(t);
    // The slider follows each input at once.
    expect(preview.sliderTime()).toBe(t);
    return drag;
  });
  await Promise.all(drags.slice(1));
  expect(preview.sliderTime()).toBe(1.3);
  expect(sampled).toEqual([0.1]);
  first.resolve();
  await Promise.all(drags);

  expect(sampled).toEqual([0.1, 1.3]);
  expect(preview.time()).toBeCloseTo(1.3, 6);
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
  expect([preview.clip(), preview.duration(), preview.time()]).toEqual([
    undefined,
    undefined,
    undefined,
  ]);
  expect(preview.clips()).toEqual([WALK, RUN, BROKEN]);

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
  expect(preview.clip()).toBeUndefined();
  expect(preview.status()).toBeUndefined();
});

test("a Clip that fails to load shows why and keeps the earlier pose, which clearing still puts back", async () => {
  const { client, preview: makePreview } = await heroApp();
  const preview = makePreview();
  await preview.target("hero", "icicle.scene:hero.rig#scene");
  await preview.pick(WALK);
  await preview.scrub(1);

  await preview.pick(BROKEN);
  expect(preview.status()).toEqual({ kind: "clipFailed", error: expect.any(String) });
  expect([preview.clip(), preview.time(), preview.duration()]).toEqual([WALK, 1, 2]);
  expect((await hips(client)).translation).toEqual([1, 1, 0]);

  await preview.clear();
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
  expect(preview.status()).toBeUndefined();
});

test("an App without AnimationPlugin keeps its Scene Instance inspector working", async () => {
  const { preview: makePreview } = await heroApp([]);
  const preview = makePreview();
  await preview.target("hero", "icicle.scene:hero.rig#scene");

  expect(preview.status()).toEqual({ kind: "unsupported" });
  await preview.pick(WALK);
  expect(preview.duration()).toBeUndefined();
  expect(preview.supported()).toBe(false);
  await preview.clear();
  await preview.target(undefined);
  expect(preview.status()).toBeUndefined();
});

test("a Clip picked while another is loading is the one posed", async () => {
  const { client, preview: makePreview } = await heroApp();
  const preview = makePreview();
  await preview.target("hero", "icicle.scene:hero.rig#scene");

  const first = preview.pick(WALK);
  await preview.pick(RUN);
  await first;
  expect([preview.clip(), preview.time(), preview.status()]).toEqual([RUN, 0, undefined]);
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
  expect([editor.clip(), editor.time(), editor.duration()]).toEqual([RUN, 1, 2]);

  await agent.call("animation.clear_preview", {});
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
  expect([editor.clip(), editor.time()]).toEqual([undefined, undefined]);

  await agent.call("animation.preview", { entity: "hero", clip: RUN, time: 1 });
  const previous = await client.call("world.get_components", { entity: "hero/Hips" });
  await agent.call("asset.reload", { ref: scene });
  await app.assets.settled();
  app.step(0);
  const current = await client.call("world.get_components", { entity: "hero/Hips" });
  expect(current.entity).not.toBe(previous.entity);
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
  expect([editor.clip(), editor.time()]).toEqual([undefined, undefined]);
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
  expect(preview.status()).toEqual({
    kind: "failed",
    error: expect.stringContaining(`Spawning Scene ${scene} failed`),
  });
  expect(preview.ready()).toBe(false);
  await preview.pick(clip);
  expect(preview.status()).toEqual({
    kind: "failed",
    error: expect.stringContaining(`Spawning Scene ${scene} failed`),
  });
  expect(preview.time()).toBeUndefined();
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
  expect(preview.time()).toBe(1);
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
      expect(preview.time()).toBe(1.5);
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
    expect(preview.time()).toBe(1);
    expect(preview.ready()).toBe(false);
    expect((await hips(client)).translation).toEqual([1, 1, 0]);
  } finally {
    decoder.resolve();
  }
  await expect.poll(() => preview.ready()).toBe(true);
  expect(preview.time()).toBeUndefined();
});

/** Stands in for requestAnimationFrame: `advance` runs the frame asked for `ms` after the last one. */
function fakeFrames() {
  let next: Optional<(now: number) => void>;
  let now = 1000;
  const frame: FrameRequest = (callback) => {
    next = callback;
    return () => {
      if (next === callback) next = undefined;
    };
  };
  return {
    frame,
    asked: () => next !== undefined,
    advance(ms: number) {
      now += ms;
      const run = next;
      next = undefined;
      run?.(now);
    },
  };
}

type ClipKeys = InspectionMethods["animation.clip_keys"]["result"];

/**
 * Hero posed with Walk, 2 s long, at its start; frames are fake and the times sampled recorded.
 * `clipKeys`, when given, answers `animation.clip_keys` in the App's place.
 */
async function walking(clipKeys?: (clip: string) => Promise<ClipKeys>) {
  const { client, preview: makePreview } = await heroApp();
  const times: number[] = [];
  let inFlight = 0;
  let most = 0;
  const methods: string[] = [];
  const recorded: typeof client = {
    async call(method, params) {
      methods.push(method);
      if (method === "animation.clip_keys" && clipKeys)
        return clipKeys((params as { clip: string }).clip) as never;
      if (method !== "animation.preview") return client.call(method, params);
      times.push((params as { time: number }).time);
      most = Math.max(most, ++inFlight);
      try {
        return await client.call(method, params);
      } finally {
        inFlight--;
      }
    },
  };
  const frames = fakeFrames();
  const preview = makePreview(recorded, { frame: frames.frame });
  await preview.target("hero", "icicle.scene:hero.rig#scene");
  await preview.pick(WALK);
  const sampled = (time: number) =>
    vi.waitFor(() => {
      expect(times.at(-1)).toBeCloseTo(time, 6);
      expect(inFlight).toBe(0);
    });
  return { client, preview, frames, times, methods, most: () => most, sampled };
}

test("playing samples the time each frame reaches at the speed set, with one sample in flight at a time", async () => {
  const { preview, frames, most, sampled } = await walking();
  preview.play();
  expect(preview.playing()).toBe(true);
  frames.advance(0);
  frames.advance(250);
  frames.advance(250);
  await sampled(0.5);
  expect(preview.sliderTime()).toBe(0.5);
  expect(most()).toBe(1);

  await preview.scrub(0);
  expect(preview.playing()).toBe(false);
  preview.settings.speed.set(2);
  preview.play();
  frames.advance(0);
  frames.advance(250);
  frames.advance(250);
  await sampled(1);
  expect(most()).toBe(1);
});

test("with Loop on, playing past the end wraps to the start; with it off, it stops at the end and pauses; Play there starts over", async () => {
  const { preview, frames, sampled } = await walking();
  expect(preview.settings.loop.get()).toBe(true);
  preview.play();
  frames.advance(0);
  frames.advance(1000);
  frames.advance(1500);
  await sampled(0.5);
  expect(preview.playing()).toBe(true);

  preview.settings.loop.set(false);
  frames.advance(1000);
  frames.advance(1000);
  expect(preview.playing()).toBe(false);
  expect(frames.asked()).toBe(false);
  await sampled(2);
  expect(preview.sliderTime()).toBe(2);

  preview.play();
  frames.advance(0);
  frames.advance(500);
  await sampled(0.5);
});

test("stepping pauses and moves one frame of 1/30 s, within the Clip; Home and End go to its ends", async () => {
  const { preview, frames, sampled } = await walking();
  await preview.scrub(0.5);
  preview.play();
  frames.advance(0);
  await preview.step(1);
  expect(preview.playing()).toBe(false);
  await sampled(0.5 + 1 / 30);
  await preview.step(-1);
  await preview.step(-1);
  await sampled(0.5 - 1 / 30);

  await preview.toEnd();
  await sampled(2);
  await preview.step(1);
  await sampled(2);
  await preview.toStart();
  await sampled(0);
  await preview.step(-1);
  await sampled(0);
});

test("the frame shown is the time at 30 frames a second, rounded", () => {
  expect(frameOf(1.23)).toBe(37);
  expect(frameOf(4)).toBe(120);
  expect(frameOf(0.016)).toBe(0);
});

test("targeting the same Scene Instance again, as when a Joint under it is selected, keeps the preview; another instance clears it", async () => {
  const { client, preview, methods, sampled } = await walking();
  await client.call("world.spawn_entity", {
    sceneId: "twin",
    components: { "icicle.SceneInstance": { scene: "icicle.scene:hero.rig#scene" } },
  });
  await preview.scrub(1);
  await sampled(1);
  methods.length = 0;

  // No Scene given: the instance's own is read.
  await preview.target("hero");
  expect([preview.clip(), preview.time()]).toEqual([WALK, 1]);
  expect(preview.clips()).toEqual([WALK, RUN, BROKEN]);
  expect(methods).not.toContain("animation.clear_preview_for");
  expect((await hips(client)).translation).toEqual([1, 1, 0]);

  await preview.target("twin");
  expect(methods).toContain("animation.clear_preview_for");
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
});

test("Play Mode, a new target or the panel closing stops playing", async () => {
  const { preview, frames } = await walking();
  preview.play();
  frames.advance(0);
  preview.cancelPending();
  expect([preview.playing(), frames.asked()]).toEqual([false, false]);

  preview.play();
  preview.pause();
  expect([preview.playing(), frames.asked()]).toEqual([false, false]);

  preview.play();
  await preview.target(undefined);
  expect([preview.playing(), frames.asked()]).toEqual([false, false]);
});

test("the timeline's target is the selected Scene Instance, or else the nearest one above the selected Entity", () => {
  const scene = "icicle.scene:hero.rig#scene";
  const entities = new Map<number, TreeEntity>([
    [1, { entity: 1, sceneId: "hero", components: ["icicle.SceneInstance"] }],
    [2, { entity: 2, sceneId: "hero/Hips", parent: 1, components: ["icicle.ChildOf"] }],
    [3, { entity: 3, sceneId: "hero/Hips/Spine", parent: 2, components: ["icicle.ChildOf"] }],
    [4, { entity: 4, sceneId: "lamp", components: [] }],
  ]);
  const instance = { "icicle.SceneInstance": { scene } };
  expect(timelineTarget({ entity: 1 }, instance, entities)).toEqual({ entity: 1, scene });
  expect(timelineTarget({ entity: 3 }, {}, entities)).toEqual({ entity: 1 });
  expect(timelineTarget({ entity: 4 }, {}, entities)).toBeUndefined();
  expect(timelineTarget(undefined, {}, entities)).toBeUndefined();
});

/** Keys of Walk as if it moved Hips and Spine, at times that partly coincide. */
const twoTargets = async (clip: string): Promise<ClipKeys> => ({
  clip,
  duration: 2,
  targets: [
    { target: 1, targetPath: "Rig/Hips", paths: ["rotation", "translation"], times: [0, 0.5, 1] },
    { target: 2, targetPath: "Rig/Hips/Spine", paths: ["rotation"], times: [0.5, 1.5] },
  ],
});

test("the posed Clip's key times are read once from the App, by Animation Target", async () => {
  const { preview, methods } = await walking();
  await expect
    .poll(() => preview.keys())
    .toEqual({
      summary: [0, 2],
      targets: [{ target: HIPS, paths: ["translation"], times: [0, 2] }],
    });
  await preview.scrub(1);
  await preview.scrub(1.5);
  expect(methods.filter((m) => m === "animation.clip_keys")).toHaveLength(1);
});

test("the summary row's times are every Animation Target's, once each, in order", async () => {
  expect(summaryOf((await twoTargets(WALK)).targets)).toEqual([0, 0.5, 1, 1.5]);
  const { preview } = await walking(twoTargets);
  await expect.poll(() => preview.keys()?.summary).toEqual([0, 0.5, 1, 1.5]);
});

test("the next and previous key are the nearest summary key strictly after or before the time shown; past the last or first nothing moves", async () => {
  const { preview, times, sampled } = await walking(twoTargets);
  await expect.poll(() => preview.keys()).toBeDefined();
  await preview.scrub(0.7);
  await sampled(0.7);
  await preview.nextKey();
  await sampled(1);
  await preview.nextKey();
  await sampled(1.5);
  const sent = times.length;
  await preview.nextKey();
  expect(times).toHaveLength(sent);

  await preview.previousKey();
  await sampled(1);
  await preview.previousKey();
  await preview.previousKey();
  await sampled(0);
  const back = times.length;
  await preview.previousKey();
  expect(times).toHaveLength(back);
});

test("another Clip, or the Session's new timeline, asks for its keys again; an earlier Clip's late answer is dropped", async () => {
  const asked: { clip: string; answer: () => void }[] = [];
  const { preview, client } = await walking(
    (clip) =>
      new Promise((resolve) =>
        asked.push({ clip, answer: () => void twoTargets(clip).then(resolve) }),
      ),
  );
  await expect.poll(() => asked.map((a) => a.clip)).toEqual([WALK]);
  await preview.pick(RUN);
  await expect.poll(() => asked.map((a) => a.clip)).toEqual([WALK, RUN]);
  asked[1]?.answer();
  await expect.poll(() => preview.keys()).toBeDefined();
  const run = preview.keys();
  asked[0]?.answer();
  await new Promise((resolve) => setTimeout(resolve, 20));
  expect(preview.keys()).toBe(run);

  // The App rebuilt: its Session's new timeline reads the keys of the Clip posed.
  preview.dispose();
  const methods: string[] = [];
  const next = timeline(
    {
      call: (method, params) => {
        methods.push(method);
        return client.call(method, params);
      },
    } as typeof client,
    async (_entity, receive) => {
      receive(await client.call("animation.preview_state", { entity: "hero" }));
      return () => {};
    },
  );
  await next.target("hero", "icicle.scene:hero.rig#scene");
  await expect.poll(() => next.keys()?.summary).toEqual([0, 2]);
  expect(methods.filter((m) => m === "animation.clip_keys")).toHaveLength(1);
});
