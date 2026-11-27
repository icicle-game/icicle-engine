import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  SceneId,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { camera2d, camera3d, Projection } from "./camera.ts";
import { ParticleRuntime } from "./particles.ts";
import { ParticleSystem } from "./particles-ecs.ts";
import { Renderer } from "./render-plugin.ts";
import { RenderPlugins } from "./render-plugins.ts";

const redVfxToml = `
format = "icicle.vfx@1"

[[emitters]]
name = "sparks"
capacity = 64
duration = 2.0
looping = true

[emitters.spawn]
rate = 0.0

[[emitters.spawn.bursts]]
time = 0.0
count = 4
cycles = 1
interval = 0.0

[emitters.shape]
kind = "point"

[emitters.init]
lifetime = [5.0, 5.0]
speed = [0.0, 0.0]
size = [1.8, 1.8]
color = [1.0, 0.1, 0.1, 1.0]

[emitters.render]
mode = "billboard"
blend = "premultiplied"
`;

async function createTestApp(mode: "play" | "edit", files: Record<string, string | Uint8Array>) {
  const source = memoryAssetSource("acme.files", files);
  const game = definePlugin({
    name: "acme",
    requires: [RenderPlugins],
    register: [source],
  });
  const app = createApp({
    plugins: [InspectionPlugin, game],
    mode,
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async () => {},
    },
    configure: { "icicle.render": { width: 32, height: 32 } },
  });
  await app.start();
  return app;
}

test("scenes with no ParticleSystem add zero particle passes to RenderGraph", async () => {
  const app = await createTestApp("play", {});
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 4] }]);
  app.step(1 / 60);
  const client = createInspectionClient(serveInspection(app));
  await client.call("render.ready");
  app.step(1 / 60);

  const snap = await client.call("render.graph_snapshot");
  expect(snap.passes.some((p) => p.feature.startsWith("icicle.particles"))).toBe(false);
  const stats = await client.call("particles.stats", {});
  expect(stats.systems).toBe(0);
  expect(stats.emitters).toBe(0);
  await app.dispose();
});

test("ParticlePlugin renders on forwardPlus, visibilityBuffer, and 2D paths, exposes stats/burst/counters, hot-reloads, and recovers device loss", async () => {
  const app = await createTestApp("play", { "vfx/red.ivfx": redVfxToml });
  const client = createInspectionClient(serveInspection(app));

  const vfxHandle = app.assets.load("icicle.vfx:vfx/red.ivfx");
  await app.assets.settled();
  app.world.spawn(...camera3d({ clearColor: [0, 0, 0, 1] }), [
    Transform,
    { translation: [0, 0, 4] },
  ]);
  const psEntity = app.world.spawn(
    [SceneId, "fire-1"],
    [Transform, { translation: [0, 0, 0] }],
    [ParticleSystem, { effect: vfxHandle, seed: 7 }],
  );

  // Warm up pipelines, then step to spawn the initial burst of 4 particles.
  app.step(0);
  await client.call("render.ready");
  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);

  const shotFp = await client.call("render.screenshot", { name: "fp" });
  const shotFpAgain = await client.call("render.screenshot", { name: "fp2" });
  expect(shotFp.meanColor[0] as number).toBeGreaterThan((shotFp.meanColor[1] as number) + 10);
  expect(shotFp.likelyBlank).toBe(false);
  expect(shotFpAgain.pixelHash).toBe(shotFp.pixelHash);

  // particles.stats: zero readback by default, exact GPU live count with readback: true.
  const statsNoRead = await client.call("particles.stats", {});
  expect(statsNoRead.systems).toBe(1);
  expect(statsNoRead.emitters).toBe(1);
  expect(statsNoRead.totalCapacity).toBe(64);
  expect(statsNoRead.details[0]?.emitters[0]?.alive).toBeUndefined();

  const statsRead = await client.call("particles.stats", { entity: "fire-1", readback: true });
  expect(statsRead.details[0]?.emitters[0]?.alive).toBe(4);

  // particles.burst injects an additional deterministic burst of 6 particles -> alive = 10.
  const burstRes = await client.call("particles.burst", { entity: psEntity, count: 6 });
  expect(burstRes.queued).toBe(6);
  app.step(1 / 60);
  const statsAfterBurst = await client.call("particles.stats", { readback: true });
  expect(statsAfterBurst.details[0]?.emitters[0]?.alive).toBe(10);

  // Perf counters report active emitters, capacity, spawned, and draws.
  const counters = await client.call("perf.read", {});
  expect(counters.counters["icicle.particles.emitters"]).toBe(1);
  expect(counters.counters["icicle.particles.capacity"]).toBe(64);
  expect(counters.counters["icicle.particles.spawned"]).toBe(6);
  expect(counters.counters["icicle.particles.draws"]).toBeGreaterThanOrEqual(1);

  // Switch Camera to icicle.visibilityBuffer and verify particles still render cleanly.
  const camEnt = app.world.spawn(
    ...camera3d({
      path: "icicle.visibilityBuffer",
      clearColor: [0, 0, 0, 1],
      order: 1,
    }),
    [Transform, { translation: [0, 0, 4] }],
  );
  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);
  const snapVb = await client.call("render.graph_snapshot");
  expect(
    snapVb.passes.some((p) => p.feature === "icicle.particles.render" && p.culled === null),
  ).toBe(true);
  app.world.despawn(camEnt);

  // Hot-reload .ivfx via asset.preview (change color to bright green) and verify update.
  await client.call("asset.preview", {
    ref: "icicle.vfx:vfx/red.ivfx",
    json: {
      format: "icicle.vfx@1",
      emitters: [
        {
          name: "sparks",
          capacity: 64,
          spawn: { rate: 0, bursts: [{ time: 0, count: 4, cycles: 1, interval: 0 }] },
          init: { lifetime: [5, 5], speed: [0, 0], size: [3, 3], color: [0.1, 1.0, 0.1, 1.0] },
          render: { mode: "billboard", blend: "premultiplied" },
        },
      ],
    },
  });
  await app.assets.settled();
  await client.call("particles.burst", { entity: psEntity, count: 4 });
  app.step(1 / 60);
  const shotReloaded = await client.call("render.screenshot", { name: "reloaded" });
  expect(shotReloaded.meanColor[1] as number).toBeGreaterThan(10);

  // Simulate GPU device loss and verify ParticleRuntime rebuilds without changing World Hash.
  const hashBeforeLoss = worldHash(app.world).hash;
  const oldRuntime = app.world.resource(ParticleRuntime);
  const oldSession = app.world.resource(Renderer)?.session;
  oldSession?.device.destroy();
  // Wait for onSession rebuild to complete.
  for (let i = 0; i < 40; i++) {
    await new Promise((r) => setTimeout(r, 25));
    const r = app.world.resource(Renderer);
    if (r && !r.rebuilding && r.session !== oldSession) break;
  }
  const newRuntime = app.world.resource(ParticleRuntime);
  expect(newRuntime).toBeDefined();
  expect(newRuntime).not.toBe(oldRuntime);
  expect(worldHash(app.world).hash).toBe(hashBeforeLoss);

  await app.dispose();
});

test("2D Render Path renders particles via icicle.particles.render2d", async () => {
  const app = await createTestApp("play", { "vfx/red.ivfx": redVfxToml });
  const client = createInspectionClient(serveInspection(app));

  const vfxHandle = app.assets.load("icicle.vfx:vfx/red.ivfx");
  await app.assets.settled();
  app.world.spawn(...camera2d({ clearColor: [0, 0, 0, 1] }), [
    Projection,
    { kind: "orthographic", scaling: "fixedHeight", height: 6, near: -100, far: 100 },
  ]);
  app.world.spawn(
    [Transform, { translation: [0, 0, 0] }],
    [ParticleSystem, { effect: vfxHandle, seed: 9 }],
  );

  app.step(0);
  await client.call("render.ready");
  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);

  const snap = await client.call("render.graph_snapshot");
  expect(
    snap.passes.some((p) => p.feature === "icicle.particles.render2d" && p.culled === null),
  ).toBe(true);
  const shot = await client.call("render.screenshot", { name: "2d" });
  expect(shot.meanColor[0] as number).toBeGreaterThan((shot.meanColor[1] as number) + 10);
  expect(shot.likelyBlank).toBe(false);

  await app.dispose();
});

test("particles.preview scrubs particles in Edit Mode without mutating World Hash", async () => {
  const app = await createTestApp("edit", { "vfx/red.ivfx": redVfxToml });
  const client = createInspectionClient(serveInspection(app));

  const vfxHandle = app.assets.load("icicle.vfx:vfx/red.ivfx");
  await app.assets.settled();
  app.world.spawn(...camera3d({ clearColor: [0, 0, 0, 1] }), [
    Transform,
    { translation: [0, 0, 4] },
  ]);
  app.world.spawn(
    [SceneId, "edit-fx"],
    [Transform, {}],
    [ParticleSystem, { effect: vfxHandle, seed: 3 }],
  );
  app.step(0);
  await client.call("render.ready");

  const hashBefore = worldHash(app.world).hash;
  const prevRes = await client.call("particles.preview", { entity: "edit-fx", time: 0.25 });
  expect(prevRes.active).toBe(true);
  expect(prevRes.time).toBe(0.25);

  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);

  const stats = await client.call("particles.stats", { entity: "edit-fx", readback: true });
  expect(stats.details[0]?.emitters[0]?.alive).toBe(4);
  expect(worldHash(app.world).hash).toBe(hashBefore);

  await app.dispose();
});
