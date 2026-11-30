import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import {
  type AnimationClipData,
  AnimationFinished,
  AnimationPlayer,
  AnimationPlugin,
  AnimationTarget,
  animation,
  encodeAnimationClip,
  Joint,
  MorphWeights,
  Skeleton,
  targetId,
} from "./animation.ts";
import { type App, type AppMode, createApp } from "./app.ts";
import { AssetSourceKind, type AssetStore, memoryAssetSource } from "./asset.ts";
import { ComponentKind, defineComponent, type Entity, f32, u32, vec3f } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { type AnyPlugin, definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { query, write } from "./query.ts";
import { saveScene, worldHash } from "./scene.ts";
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
