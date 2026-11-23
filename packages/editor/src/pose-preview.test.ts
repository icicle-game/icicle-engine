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
  IcicleError,
  type Importer,
  ImporterKind,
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
  import: async () => ({
    scene: new TextEncoder().encode(JSON.stringify(rig)),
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
  return { app, client };
}

test("a Scene Instance's Animation Clips are those its source file imports to, in import order; another Scene's are none", async () => {
  const { client } = await heroApp();
  const preview = posePreview(client);

  await preview.target("hero", "icicle.scene:hero.rig#scene");
  expect(preview.clips.value).toEqual([WALK, RUN, BROKEN]);

  await preview.target("plain", "icicle.scene:plain.scene.json");
  expect(preview.clips.value).toEqual([]);
});

test("a selection cleared while finding its Clips does not repopulate them", async () => {
  const { client } = await heroApp();
  const preview = posePreview(client);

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
  const { client } = await heroApp();
  const preview = posePreview(client);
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
  const { client } = await heroApp([AnimationPlugin, SlowScene]);
  const scene = "icicle.scene:slow.rig#scene";
  const clip = "icicle.animationClip:slow.rig#animation/Walk";
  await client.call("world.apply", {
    ops: [{ op: "spawn", sceneId: "slow", components: { "icicle.SceneInstance": { scene } } }],
  });
  const preview = posePreview(client);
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
  const { client } = await heroApp();
  // Holds back the reply to the first scrub until every later one has its reply.
  let first: Promise<unknown> | undefined;
  const later = Promise.withResolvers<void>();
  const slow: typeof client = {
    call(method, params) {
      const answer = client.call(method, params);
      if (method !== "animation.preview" || (params as { time: number }).time === 0) return answer;
      if (first) return answer;
      first = answer;
      return answer.then(async (r) => {
        await later.promise;
        return r;
      });
    },
  };
  const preview = posePreview(slow);
  await preview.target("hero", "icicle.scene:hero.rig#scene");
  await preview.pick(WALK);

  const drags = [0.1, 0.4, 1.7, 0.9, 1.3].map((t) => preview.scrub(t));
  await Promise.all(drags.slice(1));
  later.resolve();
  await Promise.all(drags);

  expect(preview.time.value).toBeCloseTo(1.3, 6);
  expect((await hips(client)).translation[0]).toBeCloseTo(1.3, 6);
});

test("clearing, or targeting another Scene Instance, puts the pose back and forgets the Clip; a pick still loading poses nothing after", async () => {
  const { app, client } = await heroApp();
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
  const preview = posePreview(client);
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
  const { client } = await heroApp();
  const preview = posePreview(client);
  await preview.target("hero", "icicle.scene:hero.rig#scene");
  await preview.pick(WALK);
  await preview.scrub(1);

  await preview.pick(BROKEN);
  expect(preview.status.value).toMatch(/^The Clip failed to load: ./);
  expect(preview.duration.value).toBeUndefined();
  expect((await hips(client)).translation).toEqual([1, 1, 0]);

  await preview.clear();
  expect((await hips(client)).translation).toEqual([0, 1, 0]);
  expect(preview.status.value).toBe("");
});

test("an App without the Pose Preview methods shows why it cannot pose, and clearing does not fail", async () => {
  const { client } = await heroApp();
  const without: typeof client = {
    call: (method, params) =>
      method.startsWith("animation.")
        ? Promise.reject(
            new IcicleError("icicle.method_not_found", `Method "${method}" is not registered.`),
          )
        : client.call(method, params),
  };
  const preview = posePreview(without);
  await preview.target("hero", "icicle.scene:hero.rig#scene");

  await preview.pick(WALK);
  expect(preview.status.value).toBe('Method "animation.preview" is not registered.');
  expect(preview.duration.value).toBeUndefined();
  await preview.target(undefined);
  expect(preview.status.value).toBe("");
});

test("a Clip picked while another is loading is the one posed", async () => {
  const { client } = await heroApp();
  const preview = posePreview(client);
  await preview.target("hero", "icicle.scene:hero.rig#scene");

  const first = preview.pick(WALK);
  await preview.pick(RUN);
  await first;
  expect([preview.clip.value, preview.time.value, preview.status.value]).toEqual([RUN, 0, ""]);
  await preview.scrub(1);
  expect((await hips(client)).translation).toEqual([2, 1, 0]);
});
