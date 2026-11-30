import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import {
  type AnimationClipData,
  AnimationFinished,
  AnimationPlayer,
  AnimationPlugin,
  AnimationTarget,
  animation,
  type ChannelData,
  encodeAnimationClip,
  type Interpolation,
  Joint,
  MorphWeights,
  Skeleton,
  targetId,
} from "./animation.ts";
import { type App, type AppMode, createApp } from "./app.ts";
import { AssetSourceKind, type AssetStore, memoryAssetSource } from "./asset.ts";
import {
  array,
  ComponentKind,
  defineComponent,
  type Entity,
  enumOf,
  f32,
  i32,
  mat3x3f,
  u32,
  vec3f,
  vec4f,
} from "./component.ts";
import { hash64 } from "./hash.ts";
import { ChildOf } from "./hierarchy.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { type AnyPlugin, definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { query, write } from "./query.ts";
import { loadScene, saveScene, worldHash } from "./scene.ts";
import { SceneId } from "./scene-id.ts";
import { Last, PostUpdate } from "./schedule.ts";
import { defineSystem, readMessages, SystemKind } from "./system.ts";
import { Transform } from "./transform.ts";

const HIPS = targetId("Hips");

/** An App whose Asset Source holds each clip under its name, as `icicle.animationClip:<name>`. */
async function started(
  clips: Readonly<Record<string, AnimationClipData | Uint8Array>>,
  plugins: readonly AnyPlugin[] = [],
  mode: AppMode = "play",
): Promise<App> {
  const files = Object.fromEntries(
    Object.entries(clips).map(([name, c]) => [
      name,
      c instanceof Uint8Array ? c : encodeAnimationClip(c),
    ]),
  );
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(AssetSourceKind, memoryAssetSource("game.clips", files));
    },
  });
  const app = createApp({ plugins: [AnimationPlugin, game, ...plugins], mode });
  await app.start();
  return app;
}

/** Loads the clips and waits until they are loaded; the next Step makes them ready. */
async function load(app: App, ...names: string[]): Promise<number[]> {
  const handles = names.map((n) => app.assets.load(`icicle.animationClip:${n}`));
  await app.assets.settled();
  return handles;
}

/** A Player playing `clip` in slot 0 at full weight, and a target under it. */
function rig(app: App, clip: number, id = HIPS): { player: Entity; target: Entity } {
  const player = app.world.spawn([
    AnimationPlayer,
    { clip: [clip, 0, 0, 0], weight: [1, 0, 0, 0] },
  ]);
  const target = app.world.spawn(
    [Transform],
    [AnimationTarget, { id }],
    [ChildOf, { parent: player }],
  );
  return { player, target };
}

const translation = (app: App, e: Entity) => app.world.get(e, Transform)?.translation;

test("a linear translation Channel gives its keyframe values on keyframes and the halfway values between them", async () => {
  const app = await started({
    "walk.clip": {
      channels: [
        {
          target: HIPS,
          path: "translation",
          interpolation: "linear",
          times: [0, 1, 2],
          values: [0, 0, 0, 2, 4, 6, 2, 0, 0],
        },
      ],
    },
  });
  const [walk] = (await load(app, "walk.clip")) as [number];
  const { target } = rig(app, walk);

  const seen = [0, 0.5, 0.5, 0.5].map((dt) => {
    app.step(dt);
    return translation(app, target);
  });
  expect(seen).toEqual([
    [0, 0, 0],
    [1, 2, 3],
    [2, 4, 6],
    [2, 2, 3],
  ]);
});

const deg = (d: number) => (d * Math.PI) / 180;
/** The quaternion of `d` degrees about Z. */
const aboutZ = (d: number) => [0, 0, Math.sin(deg(d) / 2), Math.cos(deg(d) / 2)];
const expectClose = (actual: Optional<readonly number[]>, expected: readonly number[]) => {
  expect(actual).toHaveLength(expected.length);
  expected.forEach((v, i) => {
    expect(actual?.[i]).toBeCloseTo(v, 6);
  });
};

test("a target with no player binds to the nearest Animation Player up its Hierarchy, Entity 0 being no exception, and keeps one written by hand", async () => {
  const at = (x: number): AnimationClipData => ({
    channels: [{ target: HIPS, path: "translation", times: [0], values: [x, 0, 0] }],
  });
  const app = await started({ "one.clip": at(1), "nine.clip": at(9) });
  const [one, nine] = (await load(app, "one.clip", "nine.clip")) as [number, number];
  const playing = (clip: number) =>
    app.world.spawn([AnimationPlayer, { clip: [clip, 0, 0, 0], weight: [1, 0, 0, 0] }]);
  const other = playing(nine);
  const root = playing(one);
  const mid = app.world.spawn([Transform], [ChildOf, { parent: root }]);
  const hips = app.world.spawn(
    [Transform],
    [AnimationTarget, { id: HIPS }],
    [ChildOf, { parent: mid }],
  );
  const byHand = app.world.spawn(
    [Transform],
    [AnimationTarget, { id: HIPS, player: other }],
    [ChildOf, { parent: mid }],
  );

  app.step(0);
  expect(other).toBe(0);
  expect(app.world.get(hips, AnimationTarget)?.player).toBe(root);
  expect(translation(app, hips)).toEqual([1, 0, 0]);
  expect(translation(app, byHand)).toEqual([9, 0, 0]);
});

test("in Edit Mode, 100 Steps leave a playing Player and its targets as they were, so the World Hash holds", async () => {
  const clip: AnimationClipData = {
    channels: [
      { target: HIPS, path: "translation", times: [0, 1], values: [0, 0, 0, 1, 0, 0] },
      { target: HIPS, path: "morphWeights", times: [0, 1], values: [0, 1] },
    ],
  };
  const app = await started({ "walk.clip": clip }, [], "edit");
  const [walk] = (await load(app, "walk.clip")) as [number];
  const { player, target } = rig(app, walk);
  app.world.insert(player, AnimationPlayer, {
    clip: [walk, walk, 0, 0],
    time: [0.5, 0, 0, 0],
    weight: [1, 0.5, 0, 0],
    weightRate: [0, -1, 0, 0],
  });
  app.world.insert(target, MorphWeights);
  app.step(1 / 60);
  const before = worldHash(app.world).hash;

  for (let i = 0; i < 100; i++) app.step(1 / 60);
  expect(worldHash(app.world).hash).toBe(before);
  expect(translation(app, target)).toEqual([0, 0, 0]);
});

test("an agent writes Player slots and reads Joints through world.apply and world.query, and asset.info lists a clip's duration and Channels", async () => {
  const walk: AnimationClipData = {
    channels: [
      { target: HIPS, path: "translation", times: [0, 2], values: [0, 0, 0, 2, 0, 0] },
      { target: HIPS, path: "rotation", interpolation: "step", times: [0], values: aboutZ(0) },
    ],
  };
  const app = await started({ "walk.clip": walk }, [InspectionPlugin]);
  const client = createInspectionClient(serveInspection(app));
  const skeleton = app.world.spawn([Skeleton]);
  const hips = app.world.spawn([Joint, { skeleton, index: 3 }], [AnimationTarget, { id: HIPS }]);

  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "hero",
        components: {
          "icicle.AnimationPlayer": {
            clip: ["icicle.animationClip:walk.clip", null, null, null],
            time: [1, 0, 0, 0],
            weight: [1, 0, 0, 0],
          },
        },
      },
      { op: "insert", entity: hips, components: { "icicle.ChildOf": { parent: "hero" } } },
    ],
  });
  await app.assets.settled();
  app.step(0);

  const { entities } = await client.call("world.query", {
    with: ["icicle.Joint"],
    select: ["icicle.Joint", "icicle.Transform"],
  });
  expect(entities).toEqual([
    {
      entity: hips,
      components: {
        "icicle.Joint": { skeleton, index: 3 },
        "icicle.Transform": { translation: [1, 0, 0], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
      },
    },
  ]);
  expect(await client.call("asset.info", { ref: "icicle.animationClip:walk.clip" })).toMatchObject({
    state: "ready",
    details: {
      duration: 2,
      channels: [
        { target: HIPS, path: "rotation", interpolation: "step", keys: 1 },
        { target: HIPS, path: "translation", interpolation: "linear", keys: 2 },
      ],
    },
  });
});

test("a Scene saves a target's player as a reference to the Player's Entity, and no player as null", async () => {
  const app = await started({});
  const player = app.world.spawn([AnimationPlayer], [SceneId, "hero"]);
  app.world.spawn([AnimationTarget, { id: HIPS, player }]);
  app.world.spawn([AnimationTarget, { id: HIPS }]);

  const { scene } = saveScene(app.world);
  expect(scene.entities.map((e) => e.components["icicle.AnimationTarget"])).toEqual([
    undefined,
    { player: "hero", id: HIPS },
    { player: null, id: HIPS },
  ]);
});

test("a linear rotation Channel turns along the shorter arc at constant angular speed, even when a keyframe is in the other hemisphere", async () => {
  const app = await started({
    "turn.clip": {
      channels: [
        {
          target: HIPS,
          path: "rotation",
          times: [0, 1],
          values: [...aboutZ(0), ...aboutZ(90).map((v) => -v)],
        },
      ],
    },
  });
  const [turn] = (await load(app, "turn.clip")) as [number];
  const { target } = rig(app, turn);

  app.step(0.25);
  // Slerp: a quarter of the way is 22.5 degrees; nlerp would give about 21.6.
  expectClose(app.world.get(target, Transform)?.rotation, aboutZ(22.5));
  app.step(0.25);
  expectClose(app.world.get(target, Transform)?.rotation, aboutZ(45));
});

test("a cubicSpline Channel follows the Hermite curve of its values and tangents scaled by the keyframe gap, and its rotations come out unit length", async () => {
  const unused = [9, 9, 9];
  const app = await started({
    "ease.clip": {
      channels: [
        {
          target: HIPS,
          path: "translation",
          interpolation: "cubicSpline",
          times: [0, 2],
          // Each keyframe: in-tangent, value, out-tangent.
          values: [...unused, 0, 0, 0, 3, 0, 0, 1, 0, 0, 1, 0, 0, ...unused],
        },
        {
          target: HIPS,
          path: "rotation",
          interpolation: "cubicSpline",
          times: [0, 2],
          values: [0, 0, 0, 0, ...aboutZ(0), 0, 0, 0, 0, 0, 0, 0, 0, ...aboutZ(90), 0, 0, 0, 0],
        },
      ],
    },
  });
  const [ease] = (await load(app, "ease.clip")) as [number];
  const { target } = rig(app, ease);

  const seen = [0, 0.5, 0.5].map((dt) => {
    app.step(dt);
    return app.world.get(target, Transform);
  });
  // x(u) = h10(u)·2·3 + h01(u)·1 + h11(u)·2·1 at u = 0, 1/4, 1/2.
  expect(seen.map((t) => t?.translation[0])).toEqual([0, 0.90625, 1]);
  // Zero tangents: halfway is the normalized average, 45 degrees.
  expectClose(seen[2]?.rotation, aboutZ(45));
});

test("a loop slot wraps its time into the clip, and a step Channel holds each keyframe until the next", async () => {
  const app = await started({
    "bob.clip": {
      duration: 1,
      channels: [
        { target: HIPS, path: "translation", times: [0, 1], values: [0, 0, 0, 2, 0, 0] },
        {
          target: HIPS,
          path: "scale",
          interpolation: "step",
          times: [0, 0.5],
          values: [1, 1, 1, 2, 2, 2],
        },
      ],
    },
  });
  const [bob] = (await load(app, "bob.clip")) as [number];
  const { player, target } = rig(app, bob);

  app.step(0.75);
  expect(app.world.get(target, Transform)).toMatchObject({
    translation: [1.5, 0, 0],
    scale: [2, 2, 2],
  });
  app.step(0.5);
  expect(app.world.get(player, AnimationPlayer)?.time[0]).toBe(0.25);
  expect(app.world.get(target, Transform)).toMatchObject({
    translation: [0.5, 0, 0],
    scale: [1, 1, 1],
  });
});

test("a once slot stops on the clip's last keyframe and writes AnimationFinished once", async () => {
  const finished: unknown[] = [];
  const watch = definePlugin({
    name: "watch",
    build(app) {
      app.addSystems(Last, [
        defineSystem({
          id: "watch.finished",
          params: { m: readMessages(AnimationFinished) },
          run: ({ m }) => {
            for (const value of m) finished.push({ ...value });
          },
        }),
      ]);
    },
  });
  const app = await started(
    {
      "wave.clip": {
        channels: [
          { target: HIPS, path: "translation", times: [0, 1], values: [0, 0, 0, 4, 0, 0] },
        ],
      },
    },
    [watch],
  );
  const [wave] = (await load(app, "wave.clip")) as [number];
  const { player, target } = rig(app, wave);
  app.world.insert(player, AnimationPlayer, {
    clip: [0, wave, 0, 0],
    weight: [0, 1, 0, 0],
    mode: ["loop", "once", "loop", "loop"],
  });

  app.step(0.75);
  expect(finished).toEqual([]);
  app.step(0.5);
  expect(finished).toEqual([{ player, slot: 1 }]);
  app.step(0.5);
  expect(finished).toHaveLength(1);
  expect(app.world.get(player, AnimationPlayer)?.time[1]).toBe(1);
  expect(translation(app, target)).toEqual([4, 0, 0]);
});

test("slots that drive the same property blend by their normalized weights, rotations in one hemisphere, and what no slot drives stays as it was", async () => {
  const app = await started({
    "a.clip": {
      channels: [
        { target: HIPS, path: "translation", times: [0], values: [2, 0, 0] },
        { target: HIPS, path: "rotation", times: [0], values: aboutZ(0) },
      ],
    },
    "b.clip": {
      channels: [
        { target: HIPS, path: "translation", times: [0], values: [0, 4, 0] },
        { target: HIPS, path: "rotation", times: [0], values: aboutZ(90).map((v) => -v) },
      ],
    },
  });
  const [a, b] = (await load(app, "a.clip", "b.clip")) as [number, number];
  const { player, target } = rig(app, a);
  app.world.insert(target, Transform, { scale: [3, 3, 3] });
  const other = app.world.spawn(
    [Transform, { translation: [7, 7, 7] }],
    [AnimationTarget, { id: targetId("Spine") }],
    [ChildOf, { parent: player }],
  );
  app.world.insert(player, AnimationPlayer, { clip: [a, b, 0, 0], weight: [0.3, 0.1, 0, 0] });

  app.step(0);
  const t = app.world.get(target, Transform);
  expectClose(t?.translation as number[], [1.5, 1, 0]);
  // 3:1 between 0 and 90 degrees, normalized: the angle of 0.75 + 0.25·e^{i·45°}, doubled.
  const half = Math.atan2(0.25 * Math.sin(deg(45)), 0.75 + 0.25 * Math.cos(deg(45)));
  expectClose(t?.rotation as number[], aboutZ((2 * half * 180) / Math.PI));
  expect(t?.scale).toEqual([3, 3, 3]);
  expect(translation(app, other)).toEqual([7, 7, 7]);
});

test("crossfade fades the playing clip out and the new one in over its duration, then frees the faded slot", async () => {
  const still = (x: number): AnimationClipData => ({
    channels: [{ target: HIPS, path: "translation", times: [0], values: [x, 0, 0] }],
  });
  const app = await started({ "a.clip": still(0), "b.clip": still(4) });
  const [a, b] = (await load(app, "a.clip", "b.clip")) as [number, number];
  const { player, target } = rig(app, 0);
  animation.play(app.world, player, "icicle.animationClip:a.clip");
  app.step(0);
  animation.crossfade(app.world, player, "icicle.animationClip:b.clip", 0.5);

  const seen = [0.25, 0.25, 0.25].map((dt) => {
    app.step(dt);
    const p = app.world.get(player, AnimationPlayer);
    return { clip: p?.clip, weight: p?.weight, x: translation(app, target)?.[0] };
  });
  expect(seen).toEqual([
    { clip: [a, b, 0, 0], weight: [0.5, 0.5, 0, 0], x: 2 },
    { clip: [0, b, 0, 0], weight: [0, 1, 0, 0], x: 4 },
    { clip: [0, b, 0, 0], weight: [0, 1, 0, 0], x: 4 },
  ]);
});

const Lamp = defineComponent("game.Lamp", {
  color: vec3f.animatable(),
  power: f32.animatable(),
  level: u32.animatable(),
  serial: u32,
});
const lamps = definePlugin({
  name: "game.lamps",
  build(app) {
    app.add(ComponentKind, Lamp);
  },
});

test("any Plugin's Component with animatable fields gets an apply System in icicle.animation, before Transform propagation", async () => {
  const app = await started({}, [lamps]);
  const schedule = app.scheduleReport().schedules.find((s) => s.id === PostUpdate);
  const ids = schedule?.systems.map((s) => s.id) ?? [];
  const lamp = schedule?.systems.find((s) => s.id === "icicle.animation.apply.game.Lamp");

  expect(lamp).toMatchObject({ sets: ["icicle.animation"], write: ["game.Lamp"], edit: "skip" });
  expect(ids.indexOf("icicle.animation.apply.icicle.Transform")).toBeGreaterThan(
    ids.indexOf("icicle.animation.advance"),
  );
  expect(ids.indexOf("icicle.animation.apply.game.Lamp")).toBeLessThan(
    ids.indexOf("icicle.transform.propagate"),
  );
});

test("a Plugin replaces a generated apply System by name, like any other System", async () => {
  const pinned = definePlugin({
    name: "pinned",
    requires: [AnimationPlugin],
    build(app) {
      app.replace(
        SystemKind,
        "icicle.animation.apply.icicle.Transform",
        defineSystem({
          id: "pinned.apply",
          params: { q: query([write(Transform)], { with: [AnimationTarget] }) },
          run: ({ q }) =>
            q.forEach((t) => {
              t.translation = [5, 5, 5];
            }),
        }),
      );
    },
  });
  const app = await started({}, [pinned]);
  const { target } = rig(app, 0);

  app.step(0);
  expect(translation(app, target)).toEqual([5, 5, 5]);
  const apply = app
    .scheduleReport()
    .schedules.find((s) => s.id === PostUpdate)
    ?.systems.find((s) => s.id === "icicle.animation.apply.icicle.Transform");
  expect(apply).toMatchObject({ overriddenBy: "pinned", sets: ["icicle.animation"] });
});

test("Property Paths drive a whole field, one item of it, a scalar, Morph Target weights, and integer fields by step", async () => {
  const app = await started(
    {
      "glow.clip": {
        channels: [
          { target: HIPS, path: "game.Lamp.color", times: [0, 1], values: [0, 0, 0, 1, 2, 3] },
          { target: HIPS, path: "game.Lamp.power", times: [0, 1], values: [0, 10] },
          {
            target: HIPS,
            path: "game.Lamp.level",
            interpolation: "step",
            times: [0, 0.5, 1],
            values: [1, 7, 3],
          },
          { target: HIPS, path: "morphWeights", times: [0, 1], values: [0, 0, 1, 0.5] },
          { target: HIPS, path: "icicle.MorphWeights.weights[5]", times: [0, 1], values: [0, 1] },
        ],
      },
    },
    [lamps],
  );
  const [glow] = (await load(app, "glow.clip")) as [number];
  const { target } = rig(app, glow);
  app.world.insert(target, Lamp, { serial: 9 });
  app.world.insert(target, MorphWeights);

  app.step(0.75);
  expect(app.world.get(target, Lamp)).toEqual({
    color: [0.75, 1.5, 2.25],
    power: 7.5,
    level: 7,
    serial: 9,
  });
  expect(app.world.get(target, MorphWeights)?.weights.slice(0, 7)).toEqual([
    0.75, 0.375, 0, 0, 0, 0.75, 0,
  ]);
});

test("a clip that is cut short, or has a Channel its Property Path cannot drive, fails to load, and the error names the path and why", async () => {
  const one = (path: string, values: number[], interpolation?: "linear"): AnimationClipData => ({
    channels: [
      { target: HIPS, path, times: [0, 1], values, ...(interpolation && { interpolation }) },
    ],
  });
  const bad = {
    "a.clip": one("game.Nope.power", [0, 1]),
    "b.clip": one("game.Lamp.bogus", [0, 1]),
    "c.clip": one("game.Lamp.serial", [0, 1]),
    "d.clip": one("game.Lamp.color[2]", [0, 0, 1, 1]),
    "e.clip": one("game.Lamp.level", [0, 1], "linear"),
    "f.clip": one("rotation", [0, 0, 0, 1, 0, 0]),
    "g.clip": one("power", [0, 1]),
    "i.clip": one("constructor", [0, 1]),
    "j.clip": one("game.Lamp.constructor", [0, 1]),
    "h.clip": encodeAnimationClip(one("game.Lamp.power", [0, 1])).slice(0, -4),
  };
  const app = await started(bad, [lamps]);
  const handles = await load(app, ...Object.keys(bad));
  app.step(0);

  expect(handles.map((h) => app.assets.info(h).error)).toEqual([
    'Property Path "game.Nope.power" names no registered Component "game.Nope".',
    'Property Path "game.Lamp.bogus" names no field "bogus" of "game.Lamp".',
    'Property Path "game.Lamp.serial" names a field that is not animatable.',
    'Property Path "game.Lamp.color[2]" drives items 2 to 3, but its field has 3.',
    'Property Path "game.Lamp.level" drives integers, which only step interpolation can.',
    'Property Path "rotation" drives a rotation, which takes 4 numbers per keyframe, not 3.',
    'Property Path "power" is not "<Component>.<field>" with an optional "[index]".',
    'Property Path "constructor" is not "<Component>.<field>" with an optional "[index]".',
    'Property Path "game.Lamp.constructor" names no field "constructor" of "game.Lamp".',
    'The clip ends before Channel "game.Lamp.power" does.',
  ]);
});

test.each([
  { interpolation: "linear", times: [0, 2, 1], values: [0, 1, 2] },
  { interpolation: "cubicSpline", times: [0, 1, 1], values: [0, 0, 0, 0, 1, 0, 0, 2, 0] },
] as const)("a $interpolation Channel with unordered keyframes fails to load", async (channel) => {
  const app = await started({
    "unordered.clip": {
      channels: [
        { target: HIPS, path: "scale", times: [0], values: [1, 1, 1] },
        { target: HIPS, path: "morphWeights", ...channel },
      ],
    },
  });
  const [handle] = (await load(app, "unordered.clip")) as [number];
  app.step(0);

  expect(app.assets.info(handle)).toMatchObject({
    state: "failed",
    error:
      '"unordered.clip" Channel 1 ("morphWeights") must have finite, strictly increasing keyframe times.',
  });
});

test("advance and every apply System read clips from the Pages, so none is Pinned", async () => {
  const app = await started({}, [lamps]);
  const systems = app.scheduleReport().schedules.find((s) => s.id === PostUpdate)?.systems ?? [];
  const animation = systems.filter((s) => /^icicle\.animation\.(advance|apply\..+)$/.test(s.id));

  expect(animation.map((s) => s.id)).toEqual([
    "icicle.animation.advance",
    "icicle.animation.apply.icicle.Transform",
    "icicle.animation.apply.icicle.MorphWeights",
    "icicle.animation.apply.game.Lamp",
  ]);
  for (const s of animation) {
    expect(s).toMatchObject({ pinned: false });
    expect(s.read).not.toContain("icicle.Assets");
  }
});

test("after a clip is reloaded, targets follow its new keyframes; after it is released, nothing drives them", async () => {
  const slide = (x: number): AnimationClipData => ({
    channels: [{ target: HIPS, path: "translation", times: [0, 2], values: [0, 0, 0, x, 0, 0] }],
  });
  const app = await started({ "walk.clip": slide(2) });
  const [walk] = (await load(app, "walk.clip")) as [number];
  const { target } = rig(app, walk);
  app.step(0);
  app.step(1);
  expect(translation(app, target)).toEqual([1, 0, 0]);

  await (app.assets as AssetStore).write("walk.clip", encodeAnimationClip(slide(8)));
  app.assets.reload("icicle.animationClip:walk.clip");
  await app.assets.settled();
  app.step(0);
  expect(translation(app, target)).toEqual([4, 0, 0]);

  app.assets.release("icicle.animationClip:walk.clip");
  app.world.insert(target, Transform, { translation: [9, 9, 9] });
  app.step(0.5);
  expect(translation(app, target)).toEqual([9, 9, 9]);
});

const slide = (x: number, id = HIPS): AnimationClipData => ({
  channels: [{ target: id, path: "translation", times: [0, 2], values: [0, 0, 0, x, 0, 0] }],
});
const SPINE = targetId("Spine");
/** Holds the hips at `x` and the spine at ten times it. */
const still = (x: number): AnimationClipData => ({
  channels: [
    { target: HIPS, path: "translation", times: [0], values: [x, 0, 0] },
    { target: SPINE, path: "translation", times: [0], values: [10 * x, 0, 0] },
  ],
});

test("a slot given another clip, and a target given another Player or Target Id, are driven by those from the next Step", async () => {
  const app = await started({ "a.clip": still(1), "b.clip": still(2) });
  const [a, b] = (await load(app, "a.clip", "b.clip")) as [number, number];
  const { player, target } = rig(app, a);
  const other = rig(app, b);
  const x = () => [target, other.target].map((e) => translation(app, e)?.[0]);
  app.step(0);
  expect(x()).toEqual([1, 2]);

  app.world.insert(player, AnimationPlayer, { clip: [b, 0, 0, 0], weight: [1, 0, 0, 0] });
  app.step(0);
  expect(x()).toEqual([2, 2]);

  app.world.insert(player, AnimationPlayer, { clip: [a, b, 0, 0], weight: [0.25, 0.75, 0, 0] });
  app.step(0);
  expect(x()).toEqual([1.75, 2]);

  app.world.insert(target, AnimationTarget, { id: SPINE, player });
  app.step(0);
  expect(x()).toEqual([17.5, 2]);

  app.world.insert(target, AnimationTarget, { id: SPINE, player: other.player });
  app.step(0);
  expect(x()).toEqual([20, 2]);

  // No slot of it has weight, so its targets stay where they were.
  app.world.insert(other.player, AnimationPlayer, { clip: [b, 0, 0, 0], weightRate: [1, 0, 0, 0] });
  app.world.insert(target, Transform, { translation: [5, 0, 0] });
  app.step(0);
  expect(x()).toEqual([5, 2]);
});

test("joints despawned and spawned again in their rows, and a Player in another's place, follow what they are now", async () => {
  const app = await started({ "a.clip": still(1), "b.clip": still(2) });
  const [a, b] = (await load(app, "a.clip", "b.clip")) as [number, number];
  const { player, target } = rig(app, a);
  app.step(0);
  expect(translation(app, target)).toEqual([1, 0, 0]);

  app.world.despawn(target);
  const joint = (id: number) =>
    app.world.spawn([Transform], [AnimationTarget, { id }], [ChildOf, { parent: player }]);
  const joints = [joint(SPINE), joint(HIPS)];
  app.step(0);
  expect(joints.map((e) => translation(app, e)?.[0])).toEqual([10, 1]);

  app.world.despawn(player);
  const next = rig(app, b);
  app.step(0);
  expect(translation(app, next.target)).toEqual([2, 0, 0]);

  // Its targets are no one's once only the Player is gone.
  app.world.remove(next.player, AnimationPlayer);
  app.world.insert(next.target, Transform, { translation: [7, 0, 0] });
  app.step(0);
  expect(translation(app, next.target)).toEqual([7, 0, 0]);
});

test("Players sharing a clip, their targets' rows interleaved, each pose theirs at their own time, forward and back", async () => {
  const app = await started({
    "slide.clip": {
      channels: [
        ...slide(8).channels,
        // Other key times, so what is found in one Channel's keys is not where the other's are.
        {
          target: HIPS,
          path: "scale",
          times: [0.5, 0.75, 1, 1.25, 1.5],
          values: [1, 1, 1, 2, 1, 1, 4, 1, 1, 8, 1, 1, 16, 1, 1],
        },
      ],
    },
  });
  const [clip] = (await load(app, "slide.clip")) as [number];
  const at = (t: number) =>
    ({ clip: [clip, 0, 0, 0], time: [t, 0, 0, 0], weight: [1, 0, 0, 0] }) as const;
  const times = [0, 0.25, 0.5, 0.75, 1, 1.125, 1.5, 1.75];
  const players = times.map((t) =>
    app.world.spawn([AnimationPlayer, at(t) as Partial<AnimationPlayer>]),
  );
  const order = [3, 0, 7, 1, 5, 2, 6, 4, 3, 0, 7, 1, 5, 2, 6, 4];
  const targets = order.map((i) =>
    app.world.spawn([Transform], [AnimationTarget, { id: HIPS, player: players[i] as Entity }]),
  );
  const poses = () =>
    targets.map((e) => {
      const t = app.world.get(e, Transform);
      return [t?.translation[0], t?.scale[0]];
    });
  app.step(0);
  const forward = [0, 1, 2, 3, 4, 4.5, 6, 7];
  const scales = [1, 1, 1, 2, 4, 6, 16, 16];
  expect(poses()).toEqual(order.map((i) => [forward[i], scales[i]]));

  // The last time first.
  players.forEach((p, i) => {
    app.world.insert(p, AnimationPlayer, at(times[7 - i] as number) as Partial<AnimationPlayer>);
  });
  app.step(0);
  expect(poses()).toEqual(order.map((i) => [forward[7 - i], scales[7 - i]]));
});

test("after a Scene saved halfway is loaded again, replaying its Steps gives the same World Hashes", async () => {
  const app = await started({ "a.clip": slide(8), "b.clip": slide(-2) });
  const [a, b] = (await load(app, "a.clip", "b.clip")) as [number, number];
  for (let i = 0; i < 3; i++) {
    const player = app.world.spawn(
      [
        AnimationPlayer,
        {
          clip: [a, b, 0, 0],
          time: [i / 4, 0, 0, 0],
          weight: [1, 0, 0, 0],
          weightRate: [-1, 1, 0, 0],
        },
      ],
      [SceneId, `player${i}`],
    );
    app.world.spawn([Transform], [AnimationTarget, { id: HIPS, player }], [SceneId, `hips${i}`]);
  }
  const replay = () =>
    Array.from({ length: 6 }, () => {
      app.step(1 / 8);
      return worldHash(app.world).hash;
    });
  app.step(1 / 8);
  const { scene } = saveScene(app.world);
  const first = replay();
  expect(new Set(first).size).toBe(6);

  loadScene(app.world, scene, "replace");
  expect(replay()).toEqual(first);
});

const Rig = defineComponent("game.Rig", {
  gain: f32.default(2).animatable(),
  tint: vec4f.default([1, 1, 1, 1]).animatable(),
  turn: vec4f.default([0, 0, 0, 1]).animatable("rotation"),
  basis: mat3x3f.animatable(),
  bits: array(u32.default(7), 3).animatable(),
  level: i32.default(-4).animatable(),
  serial: u32.default(9),
});
const Gate = defineComponent("game.Gate", {
  mode: enumOf("shut", "ajar", "open").default("ajar").animatable(),
  steps: array(enumOf("a", "b", "c").default("b"), 2).animatable(),
  width: f32.default(1).animatable(),
});
const rigs = definePlugin({
  name: "game.rigs",
  build(app) {
    app.add(ComponentKind, Rig);
    app.add(ComponentKind, Gate);
  },
});

test("a clip drives items of fields with defaults, integers, enums and matrices by their value, and leaves the rest as they were", async () => {
  const key = (path: string, ...values: number[]) =>
    ({ target: HIPS, interpolation: "step", times: [0], path, values }) as const;
  const app = await started(
    {
      "rig.clip": {
        channels: [
          key("game.Rig.gain", 0),
          key("game.Rig.tint[1]", 0.5, 0),
          key("game.Rig.basis[2]", 3, 4, 5),
          key("game.Rig.bits[1]", 2.6),
          key("game.Rig.level", -3),
          key("game.Gate.mode", 2),
          key("game.Gate.steps[1]", 0),
        ],
      },
    },
    [rigs, lamps],
  );
  const [clip] = (await load(app, "rig.clip")) as [number];
  const { target } = rig(app, clip);
  app.world.insert(target, Rig);
  app.world.insert(target, Gate);
  // Another Component with a field of the same name.
  app.world.insert(target, Lamp, { level: 5 });

  app.step(0);
  expect(app.world.get(target, Rig)).toEqual({
    gain: 0,
    tint: [1, 0.5, 0, 1],
    turn: [0, 0, 0, 1],
    basis: [0, 0, 3, 4, 5, 0, 0, 0, 0],
    bits: [7, 3, 7],
    level: -3,
    serial: 9,
  });
  expect(app.world.get(target, Gate)).toEqual({ mode: "open", steps: ["b", "a"], width: 1 });
  expect(app.world.get(target, Lamp)?.level).toBe(5);
});

test("a rotation no slot with any weight drives is not normalized, though targets before and after it are", async () => {
  const turn = (target: number) => ({ target, path: "rotation", times: [0], values: [0, 0, 0, 2] });
  const app = await started({
    "turn.clip": { channels: [turn(HIPS), { ...turn(SPINE), path: "scale", values: [2, 2, 2] }] },
  });
  const [clip] = (await load(app, "turn.clip")) as [number];
  const { player } = rig(app, clip);
  const faded = app.world.spawn([
    AnimationPlayer,
    { clip: [clip, 0, 0, 0], weightRate: [1, 0, 0, 0] },
  ]);
  const raw = [player, player, faded, player].map((player, i) =>
    app.world.spawn(
      [Transform, { rotation: [0, 0, 0, 2] }],
      [AnimationTarget, { player, id: i === 1 ? SPINE : HIPS }],
    ),
  );
  app.step(0);
  expect(raw.map((e) => app.world.get(e, Transform)?.rotation[3])).toEqual([1, 2, 2, 1]);
});

test("a clip that gives an enum a name it has not fails the Step that applies it", async () => {
  const app = await started(
    {
      "rig.clip": {
        channels: [
          { target: HIPS, interpolation: "step", times: [0], path: "game.Gate.mode", values: [7] },
        ],
      },
    },
    [rigs],
  );
  const [clip] = (await load(app, "rig.clip")) as [number];
  app.world.insert(rig(app, clip).target, Gate);
  expect(() => app.step(0)).toThrow('"undefined" is not one of shut, ajar, open.');
});

test("of slots driving integers and enums, the heaviest gives its value, the earliest on a tie", async () => {
  const key = (level: number, mode: number): AnimationClipData => ({
    channels: [
      { target: HIPS, interpolation: "step", times: [0], path: "game.Rig.level", values: [level] },
      { target: HIPS, interpolation: "step", times: [0], path: "game.Gate.mode", values: [mode] },
    ],
  });
  const app = await started({ "a.clip": key(1, 0), "b.clip": key(-2, 2), "c.clip": key(3, 1) }, [
    rigs,
  ]);
  const clip = await load(app, "a.clip", "b.clip", "c.clip");
  const { player, target } = rig(app, 0);
  app.world.insert(target, Rig);
  app.world.insert(target, Gate);
  const after = (...weight: [number, number, number, number]) => {
    app.world.insert(player, AnimationPlayer, { clip: [...clip, 0] as never, weight });
    app.step(0);
    return [app.world.get(target, Rig)?.level, app.world.get(target, Gate)?.mode];
  };
  expect(after(0.25, 0.5, 0.375, 0)).toEqual([-2, "open"]);
  expect(after(0.25, 0.25, 0.5, 0)).toEqual([3, "ajar"]);
  expect(after(0.5, 0.25, 0.5, 0)).toEqual([1, "shut"]);
});

test("a cubicSpline rotation counts by its slot's weight after a wider field of the same Component", async () => {
  const turning = (degrees: number): AnimationClipData => {
    const zero = [0, 0, 0, 0];
    const key = [...zero, ...aboutZ(degrees), ...zero];
    return {
      channels: [
        { target: HIPS, path: "game.Rig.basis", times: [0], values: [9, 9, 9, 9, 9, 9, 9, 9, 9] },
        {
          target: HIPS,
          path: "game.Rig.turn",
          interpolation: "cubicSpline",
          times: [0, 1],
          values: [...key, ...key],
        },
      ],
    };
  };
  const app = await started(
    {
      "a.clip": turning(0),
      "b.clip": {
        channels: [{ target: HIPS, path: "game.Rig.turn", times: [0], values: aboutZ(90) }],
      },
    },
    [rigs],
  );
  const [a, b] = (await load(app, "a.clip", "b.clip")) as [number, number];
  const { player, target } = rig(app, a);
  app.world.insert(target, Rig);
  app.world.insert(player, AnimationPlayer, {
    clip: [a, b, 0, 0],
    time: [0.5, 0, 0, 0],
    weight: [0.5, 0.5, 0, 0],
  });
  app.step(0);
  expectClose(app.world.get(target, Rig)?.turn, aboutZ(45));
});

/** The bits of every column, Chunk by Chunk. */
const columns = (app: App): string => {
  const words: string[] = [];
  for (const { components, chunks } of app.world.archetypes) {
    for (const chunk of chunks) {
      for (const c of components) {
        const column = c.object ? undefined : chunk.column(c);
        if (column) words.push(column.u32.subarray(0, chunk.length * column.stride).join());
      }
    }
  }
  return hash64(words.join(";"));
};

/** A clip of every interpolation over every kind of field, from its own pseudo-random numbers. */
function medley(seed: number): AnimationClipData {
  let s = seed;
  const next = () => {
    s = (Math.imul(s, 1103515245) + 12345) & 0x7fffffff;
    return s / 0x7fffffff;
  };
  const channels: ChannelData[] = [];
  const add = (target: number, path: string, width: number, kinds: readonly Interpolation[]) => {
    const interpolation = kinds[Math.floor(next() * kinds.length)] as Interpolation;
    const keys = 1 + Math.floor(next() * 5);
    const start = next() * 0.4;
    const times = Array.from({ length: keys }, (_, k) => start + k * 0.375 + next() * 0.25);
    const items = keys * width * (interpolation === "cubicSpline" ? 3 : 1);
    const values = Array.from({ length: items }, () => Math.fround(next() * 3 - 1));
    channels.push({ target, path, interpolation, times, values });
  };
  const all = ["step", "linear", "cubicSpline"] as const;
  for (let j = 0; j < 6; j++) {
    const target = targetId(`J${j}`);
    add(target, "rotation", 4, all);
    if (next() < 0.8) add(target, "translation", 3, all);
    if (next() < 0.5) add(target, "scale", 3, all);
    if (j > 1) continue;
    add(target, "morphWeights", 52, all);
    add(target, "icicle.MorphWeights.weights[60]", 3, all);
    add(target, "game.Rig.gain", 1, all);
    add(target, "game.Rig.tint[1]", 2, all);
    add(target, "game.Rig.basis[6]", 3, all);
    add(target, "game.Rig.bits", 3, ["step"]);
    add(target, "game.Rig.level", 1, ["step"]);
    add(target, "game.Gate.width", 1, all);
  }
  return { channels };
}

test("the bits that clips of every interpolation give every kind of field, blended 4 at a time, stay as they are", async () => {
  const names = ["a.clip", "b.clip", "c.clip", "d.clip", "e.clip"];
  const app = await started(Object.fromEntries(names.map((n, i) => [n, medley(i + 1)])), [rigs]);
  const clips = await load(app, ...names);
  const players: Entity[] = [];
  for (let i = 0; i < 80; i++) {
    const slot = (k: number) => clips[(i + k) % 5] as number;
    const player = app.world.spawn([
      AnimationPlayer,
      {
        clip: [slot(0), i % 3 === 0 ? 0 : slot(1), slot(2), slot(3)],
        time: [i * 0.07, i * 0.03, 0, 1],
        speed: [1, 0.5 + (i % 7) / 7, -1, i % 2],
        weight: [0.7, 0.3, (i % 4) / 8, 0.1],
        weightRate: [0, 0.1, -0.2, 0],
        mode: ["loop", "once", "loop", "loop"],
      },
    ]);
    players.push(player);
    let parent = player;
    for (let j = 0; j < 6; j++) {
      parent = app.world.spawn(
        [Transform, { translation: [i, j, 0], scale: [1, 2, 3] }],
        [AnimationTarget, { id: targetId(`J${(i + j) % 6}`) }],
        [ChildOf, { parent }],
      );
      if (j > 2) continue;
      app.world.insert(parent, MorphWeights);
      app.world.insert(parent, Rig, { level: j, serial: i });
      if (j === 1) app.world.insert(parent, Gate, { width: 3 });
    }
  }
  const seen: string[] = [];
  for (let i = 0; i < 24; i++) {
    if (i === 8) app.world.despawn(players[5] as Entity);
    if (i === 12) {
      animation.crossfade(app.world, players[7] as Entity, "icicle.animationClip:e.clip", 0.2);
    }
    app.step(1 / 30);
    if (i % 6 === 5) seen.push(`${worldHash(app.world).hash} ${columns(app)}`);
  }
  expect(seen).toEqual([
    "42863861d55f57ee d7e6c84e9f923dc7",
    "a3a5e82eabaeae80 0812099fc2c7d3d0",
    "e63c99eb9295874d 5d7cfb6ddeac9063",
    "df568a38043f96bf 7bd8a664756d169b",
  ]);
});
