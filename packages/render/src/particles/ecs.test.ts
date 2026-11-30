import {
  createApp,
  definePlugin,
  loadScene,
  memoryAssetSource,
  SceneId,
  saveScene,
  Transform,
  TransformPlugin,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { RenderAssetsPlugin } from "../extract/asset-kinds.ts";
import {
  countIntervalSpawns,
  ParticleEcsPlugin,
  ParticleForceField,
  ParticleStepState,
  ParticleSystem,
} from "../extract/particles-ecs.ts";
import { InheritedVisibility, VisibilityPlugin } from "../extract/visibility.ts";
import { readVfxEffect, type VfxEmitter } from "./vfx-asset.ts";

test("countIntervalSpawns computes exact additive closed-form rate and burst counts", () => {
  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "mixed",
        duration: 1.0,
        looping: true,
        startDelay: 0.1,
        spawn: {
          rate: 30,
          bursts: [
            { time: 0.0, count: 10, cycles: 2, interval: 0.25 },
            { time: 0.5, count: 5, cycles: 1, interval: 0.0 },
          ],
        },
      },
    ],
  });
  const emitter = effect.emitters[0] as VfxEmitter;

  // Stepping by small increments sums to the exact same count as one big step.
  let total = 0;
  let lastEnd = 0;
  const dt = 0.05;
  for (let i = 0; i < 40; i++) {
    const t0 = i * dt;
    const t1 = (i + 1) * dt;
    const res = countIntervalSpawns(emitter, t0, t1, "asset", 1.0);
    expect(res.spawnSeqBase).toBe(lastEnd);
    total += res.count;
    lastEnd += res.count;
  }
  const single = countIntervalSpawns(emitter, 0, 2.0, "asset", 1.0);
  expect(total).toBe(single.count);

  // Active time in [0, 2.0] with startDelay 0.1 is [0, 1.9]:
  // rate: floor(1.9 * 30) = 57
  // burst0 (0.0, 0.25) in cycle 0 (0.1, 0.35) and cycle 1 (1.1, 1.35): 4 * 10 = 40
  // burst1 (0.5) in cycle 0 (0.6) and cycle 1 (1.6): 2 * 5 = 10
  expect(single.count).toBe(57 + 40 + 10);
});

test("countIntervalSpawns respects non-looping duration clamp, loop override, and emissionScale", () => {
  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "oneshot",
        duration: 0.5,
        looping: false,
        spawn: {
          rate: 20,
          bursts: [{ time: 0.0, count: 8, cycles: 1, interval: 0.0 }],
        },
      },
    ],
  });
  const emitter = effect.emitters[0] as VfxEmitter;

  // Non-looping stops emitting after duration = 0.5s.
  const firstHalf = countIntervalSpawns(emitter, 0, 0.5, "asset", 1.0);
  expect(firstHalf.count).toBe(10 + 8);
  const afterEnd = countIntervalSpawns(emitter, 0.5, 2.0, "asset", 1.0);
  expect(afterEnd.count).toBe(0);

  // Loop override "on" keeps emitting past duration; emissionScale scales continuous rate only.
  const looped = countIntervalSpawns(emitter, 0, 1.0, "on", 2.0);
  // rate: floor(1.0 * 20 * 2.0) = 40; bursts at t=0.0, t=0.5, t=1.0 = 3 * 8 = 24
  expect(looped.count).toBe(40 + 24);
  // Strictly before cycle 2 starts (t = 0.99): 2 bursts (t=0.0, t=0.5) = 16
  expect(countIntervalSpawns(emitter, 0, 0.99, "on", 2.0).count).toBe(39 + 16);
});

test("ParticleSystem steps deterministically in Play Mode, freezes in Edit Mode, and round-trips via Scene", async () => {
  const vfxText = `
format = "icicle.vfx@1"
[[emitters]]
name = "sparks"
capacity = 128
[emitters.spawn]
rate = 20.0
`;
  const makeApp = async (mode: "play" | "edit", populate = true) => {
    const plugin = definePlugin({
      name: "acme",
      requires: [TransformPlugin, VisibilityPlugin, RenderAssetsPlugin, ParticleEcsPlugin],
      register: [memoryAssetSource("acme.files", { "spark.vfx.toml": vfxText })],
    });
    const app = createApp({ plugins: [plugin], mode });
    await app.start();
    if (!populate) return { app, e: 0 };
    const effect = app.assets.load("icicle.vfx:spark.vfx.toml");
    await app.assets.settled();
    const e = app.world.spawn(
      [SceneId, "vfx-1"],
      [Transform, { translation: [1, 2, 3] }],
      [ParticleSystem, { effect, seed: 42, playbackSpeed: 2.0 }],
    );
    app.world.spawn(
      [SceneId, "wind-1"],
      [Transform, {}],
      [ParticleForceField, { kind: "wind", shape: "global", strength: 4.5, direction: [1, 0, 0] }],
    );
    return { app, e };
  };

  // Play Mode advances time & stepCount deterministically and records step commands.
  const run1 = await makeApp("play");
  const run2 = await makeApp("play");
  expect(run1.app.world.get(run1.e, InheritedVisibility)).toBeDefined();
  for (let i = 0; i < 10; i++) {
    run1.app.step(1 / 60);
    run2.app.step(1 / 60);
  }
  const sys1 = run1.app.world.get(run1.e, ParticleSystem);
  expect(sys1?.stepCount).toBe(10);
  expect(sys1?.time).toBeCloseTo((10 * 2) / 60, 5);
  expect(worldHash(run1.app.world).hash).toBe(worldHash(run2.app.world).hash);

  const stepState = run1.app.world.resource(ParticleStepState);
  expect(stepState?.count).toBe(1);
  expect(stepState?.commands[0]?.entity).toBe(run1.e);
  expect(stepState?.commands[0]?.dt).toBeCloseTo(2 / 60, 6);

  // Scene save/load preserves ParticleSystem & ParticleForceField state and World Hash.
  const { scene: saved } = saveScene(run1.app.world);
  const run3 = await makeApp("play", false);
  loadScene(run3.app.world, saved);
  await run3.app.assets.settled();
  expect(worldHash(run3.app.world).hash).toBe(worldHash(run1.app.world).hash);

  // Edit Mode skips Update simulation so time, stepCount, and World Hash stay frozen.
  const edit = await makeApp("edit");
  const hashBefore = worldHash(edit.app.world).hash;
  for (let i = 0; i < 5; i++) edit.app.step(1 / 60);
  const editSys = edit.app.world.get(edit.e, ParticleSystem);
  expect(editSys?.time).toBe(0);
  expect(editSys?.stepCount).toBe(0);
  expect(worldHash(edit.app.world).hash).toBe(hashBefore);

  await run1.app.dispose();
  await run2.app.dispose();
  await run3.app.dispose();
  await edit.app.dispose();
});
