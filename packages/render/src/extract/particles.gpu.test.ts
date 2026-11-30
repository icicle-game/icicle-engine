import {
  AssetsResource,
  createApp,
  createInspectionClient,
  definePlugin,
  defineSystem,
  InspectionPlugin,
  memoryAssetSource,
  type Registrable,
  resMut,
  SceneId,
  serveInspection,
  Transform,
  tomlText,
  Update,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { encodeBakedMesh } from "../pools/baked-mesh.ts";
import { encodeBakedTexture } from "../textures/baked-texture.ts";
import { camera2d, camera3d, Projection } from "./camera.ts";
import { ParticleRuntime } from "./particles.ts";
import { ParticleSystem } from "./particles-ecs.ts";
import { RenderPlugins } from "./render-plugins.ts";
import { Renderer } from "./renderer.ts";
import { SceneLighting } from "./scene-lighting.ts";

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

async function createTestApp(
  mode: "play" | "edit",
  files: Record<string, string | Uint8Array>,
  register: readonly Registrable[] = [],
  budget?: number,
) {
  const source = memoryAssetSource("acme.files", files);
  const game = definePlugin({
    name: "acme",
    requires: [RenderPlugins],
    register: [source, ...register],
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
    configure: {
      "icicle.render": { width: 32, height: 32 },
      ...(budget !== undefined && { "icicle.particles": { budget } }),
    },
  });
  await app.start();
  return app;
}

test("a ParticleSystem the Residency Budget has no room for draws nothing, warns once, and is drawn once there is room", async () => {
  const big = redVfxToml.replace("capacity = 64", "capacity = 4096");
  const app = await createTestApp(
    "play",
    { "big.vfx.toml": big, "red.vfx.toml": redVfxToml },
    [],
    0,
  );
  const client = createInspectionClient(serveInspection(app));
  const [bigEffect, redEffect] = ["big", "red"].map((n) =>
    app.assets.load(`icicle.vfx:${n}.vfx.toml`),
  ) as [number, number];
  await app.assets.settled();
  const { cursor } = app.log.read();
  const first = app.world.spawn([Transform, {}], [ParticleSystem, { effect: bigEffect, seed: 7 }]);
  app.step(1 / 60);
  // The arena starts with room for 4096 particles, which the first takes.
  const second = app.world.spawn([Transform, {}], [ParticleSystem, { effect: redEffect, seed: 7 }]);
  app.step(1 / 60);
  app.step(1 / 60);
  const systems = async () =>
    (await client.call("particles.stats", {})).details.map((d) => d.entity);
  expect(await systems()).toEqual([first]);
  const reason = "The particle arena needs 742144 bytes, more than its Residency Budget of 0.";
  expect(
    app.log.read({ since: cursor, level: "warn" }).records.map((r) => [r.source, r.msg, r.data]),
  ).toEqual([
    [
      "icicle.particles.extract",
      `Entity ${second} has no particles of icicle.vfx:red.vfx.toml: ${reason}`,
      { entity: second, ref: "icicle.vfx:red.vfx.toml", reason },
    ],
  ]);

  app.world.despawn(first);
  app.step(1 / 60);
  expect(await systems()).toEqual([second]);
  await app.dispose();
});

test("an effect the Residency Budget has no room for all Emitters of takes room for none", async () => {
  const emitter = redVfxToml.slice(redVfxToml.indexOf("[[emitters]]"));
  const sized = (capacity: number) => emitter.replace("= 64", `= ${capacity}`);
  const effects = {
    "two.vfx.toml": `format = "icicle.vfx@1"\n${sized(4000)}${sized(97).replace("sparks", "more")}`,
  };
  const app = await createTestApp("play", effects, [], 0);
  const effect = app.assets.load("icicle.vfx:two.vfx.toml");
  await app.assets.settled();
  app.world.spawn([Transform, {}], [ParticleSystem, { effect, seed: 7 }]);
  app.step(1 / 60);
  app.step(1 / 60);
  const simulator = app.world.resource(ParticleRuntime)?.simulator;
  expect([simulator?.activeEmitterCount, simulator?.totalAllocatedCapacity]).toEqual([0, 0]);
  expect(app.log.read({ level: "warn" }).records).toHaveLength(1);
  await app.dispose();
});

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
  const app = await createTestApp("play", { "vfx/red.vfx.toml": redVfxToml });
  const client = createInspectionClient(serveInspection(app));

  const vfxHandle = app.assets.load("icicle.vfx:vfx/red.vfx.toml");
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

  // Hot-reload .vfx.toml via asset.preview (change color to bright green) and verify update.
  await client.call("asset.preview", {
    ref: "icicle.vfx:vfx/red.vfx.toml",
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
  // Lost while a count is being read, which the loss ends.
  const { simulator } = oldRuntime as ParticleRuntime;
  const readCounters = simulator.readCounters;
  simulator.readCounters = (handle) => {
    const counted = readCounters(handle);
    oldSession?.device.destroy();
    return counted;
  };
  await expect(client.call("particles.stats", { readback: true })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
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

test("lit particles are drawn under the current Scene Lighting", async () => {
  const lit = redVfxToml.replace("[1.0, 0.1, 0.1, 1.0]", "[1.0, 1.0, 1.0, 1.0]");
  const app = await createTestApp("play", { "lit.vfx.toml": `${lit}lit = true\n` });
  const client = createInspectionClient(serveInspection(app));
  const effect = app.assets.load("icicle.vfx:lit.vfx.toml");
  await app.assets.settled();
  app.world.spawn(...camera3d({ clearColor: [0, 0, 0, 1] }), [
    Transform,
    { translation: [0, 0, 4] },
  ]);
  app.world.spawn([Transform, {}], [ParticleSystem, { effect, seed: 7 }]);
  app.step(0);
  await client.call("render.ready");
  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);

  const under = async (sunColor: readonly [number, number, number]) => {
    const black = [0, 0, 0] as const;
    app.world.insertResource(SceneLighting, {
      sunDirection: [0, 0, 1],
      sunColor,
      sky: black,
      ground: black,
    });
    return (await client.call("render.screenshot", {})).meanColor as number[];
  };
  const [red = 0, , blue = 0] = await under([0, 0, 3]);
  expect(blue).toBeGreaterThan(red + 10);
  expect(Math.max(...(await under([0, 0, 0])).slice(0, 3))).toBeLessThan(1);
  await app.dispose();
});

test("2D Render Path renders particles via icicle.particles.render2d", async () => {
  const app = await createTestApp("play", { "vfx/red.vfx.toml": redVfxToml });
  const client = createInspectionClient(serveInspection(app));

  const vfxHandle = app.assets.load("icicle.vfx:vfx/red.vfx.toml");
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
  const app = await createTestApp("edit", { "vfx/red.vfx.toml": redVfxToml });
  const client = createInspectionClient(serveInspection(app));

  const vfxHandle = app.assets.load("icicle.vfx:vfx/red.vfx.toml");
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

test("a Texture and a Mesh that a playing effect draws with stay released once released", async () => {
  const files = {
    "vfx/textured.vfx.toml": redVfxToml.replace(
      'mode = "billboard"',
      'mode = "billboard"\ntexture = "icicle.texture:spark.tex"',
    ),
    "vfx/meshes.vfx.toml": redVfxToml.replace(
      'mode = "billboard"',
      'mode = "mesh"\nmesh = "icicle.mesh:rock.mesh"',
    ),
    "spark.tex": encodeBakedTexture({
      colorSpace: "srgb",
      usage: "atlas",
      sampler: "nearest-clamp",
      sourceSize: [1, 1],
      pixelsPerUnit: 100,
      anchor: [0.5, 0.5],
      width: 1,
      height: 1,
      levels: [new Uint8Array([255, 255, 255, 255])],
    }),
    "rock.mesh": encodeBakedMesh({
      bounds: new Float32Array([0, 0, 0, 1, 1, 0]),
      sections: [
        { material: "icicle.material:rock.material.toml", firstCluster: 0, clusterCount: 1 },
      ],
      clusters: new Uint32Array([0, 0, 3, 1]),
      clusterBounds: new Float32Array(8),
      clusterVertices: new Uint32Array([0, 1, 2]),
      clusterTriangles: new Uint8Array([0, 1, 2]),
      positions: new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]),
      normals: new Float32Array(Array.from({ length: 3 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
      attributes: new Uint32Array(9),
    }),
    "rock.material.toml": tomlText({ shadingModel: "icicle.pbr@1" }),
  };
  const refs = ["icicle.texture:spark.tex", "icicle.mesh:rock.mesh"];
  let releasing = false;
  const app = await createTestApp("play", files, [
    defineSystem({
      id: "acme.release",
      on: Update,
      params: { assets: resMut(AssetsResource) },
      run({ assets }) {
        if (releasing) for (const ref of refs) assets.release(ref);
        releasing = false;
      },
    }),
  ]);
  for (const effect of ["textured", "meshes"]) {
    app.world.spawn(
      [Transform, {}],
      [ParticleSystem, { effect: app.assets.load(`icicle.vfx:vfx/${effect}.vfx.toml`) }],
    );
  }
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 4] }]);
  await app.assets.settled();
  app.step(1 / 60);
  await app.assets.settled();
  app.step(1 / 60);
  const handles = refs.map((ref) => app.assets.load(ref));
  const states = () => handles.map((handle) => app.assets.info(handle)?.state);
  expect(states()).toEqual(["ready", "ready"]);

  releasing = true;
  for (let i = 0; i < 3; i++) {
    app.step(1 / 60);
    await app.assets.settled();
  }
  expect(states()).toEqual(["released", "released"]);
  await app.dispose();
});
