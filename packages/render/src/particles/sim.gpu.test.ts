import { createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { pbrShadingModel } from "../forward-plus/shading-models.ts";
import { createGlobalSdf } from "../gi/global-sdf.ts";
import { readMaterial } from "../materials/material.ts";
import { MaterialTable } from "../materials/material-table.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { MeshSdfPool } from "../pools/mesh-sdf-pool.ts";
import { globalSdfFeature } from "../test/global-sdf-feature.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import {
  createParticleSimulator,
  type ParticleForceFieldInput,
  type ParticleSimulator,
} from "./sim.ts";
import { readVfxEffect, type VfxEmitter } from "./vfx-asset.ts";

const identityWorld: readonly number[] = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];

function makeEmitter(overrides: Record<string, unknown> = {}): VfxEmitter {
  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [{ name: "test", capacity: 64, ...overrides }],
  });
  return effect.emitters[0] as VfxEmitter;
}

async function stepSim(
  sim: ParticleSimulator,
  extraFeatures: Parameters<typeof createRenderGraph>[1]["features"] = [],
) {
  sim.session.device.pushErrorScope("validation");
  const graph = createRenderGraph(sim.session, {
    features: [...extraFeatures, sim.feature],
  });
  graph.render([]);
  const err = await sim.session.device.popErrorScope();
  if (err) throw new Error(`WebGPU validation error: ${err.message}`);
  await sim.session.device.queue.onSubmittedWorkDone();
  return graph.snapshot();
}

test("GPU particle simulator spawns exact counts, integrates gravity, and reclaims expired particles", async () => {
  const session = await createGpuSession(navigator.gpu);
  const sim = createParticleSimulator({
    session,
    initialParticleCapacity: 128,
    initialEmitters: 8,
  });
  await sim.ready();

  const emitter = makeEmitter({
    capacity: 32,
    shape: { kind: "point" },
    init: { lifetime: [0.5, 0.5], speed: [0, 0] },
    update: { gravity: [0, -10, 0] },
  });
  const handle = sim.allocate(emitter.capacity);
  sim.setEmitter(handle, {
    emitter,
    world: identityWorld,
    seed: 123,
    spawnCount: 10,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.1,
    elapsed: 0.1,
  });
  await stepSim(sim);

  const c1 = await sim.readCounters(handle);
  expect(c1).toEqual({
    alive: 10,
    deadTop: 22,
    pingPong: 1,
    drawVertexCount: 6,
    drawInstanceCount: 10,
    eventCount: 0,
  });

  const p1 = await sim.readParticles(handle);
  expect(p1).toHaveLength(10);
  // After one step with gravity = -10 and dt = 0.1: vy = -1.0, y = -0.1
  for (const p of p1) {
    expect(p.age).toBeCloseTo(0.1, 4);
    expect(p.vy).toBeCloseTo(-1.0, 4);
    expect(p.y).toBeCloseTo(-0.1, 4);
  }

  // Advance past lifetime (0.5s total): all 10 particles expire and return to dead list.
  for (let s = 2; s <= 6; s++) {
    sim.setEmitter(handle, {
      emitter,
      world: identityWorld,
      seed: 123,
      spawnCount: 0,
      spawnSeqBase: 10,
      stepCount: s,
      dt: 0.1,
      elapsed: s * 0.1,
    });
    await stepSim(sim);
  }
  const c2 = await sim.readCounters(handle);
  expect(c2.alive).toBe(0);
  expect(c2.deadTop).toBe(32);
  expect(c2.drawInstanceCount).toBe(0);

  sim.destroy();
  session.device.destroy();
});

test("what an emitter spawns while the pipelines compile spawns at the first frame they have compiled for", async () => {
  const session = await createGpuSession(navigator.gpu);
  const sim = createParticleSimulator({ session });
  const emitter = makeEmitter({ capacity: 32, shape: { kind: "point" } });
  const handle = sim.allocate(emitter.capacity);
  const graph = createRenderGraph(session, { features: [sim.feature] });
  let spawned = 0;
  const step = (spawnCount: number, reset = false) => {
    const stepCount = spawned + 1;
    const spawnSeqBase = reset ? 0 : spawned;
    sim.setEmitter(handle, {
      emitter,
      world: identityWorld,
      seed: 123,
      spawnCount,
      spawnSeqBase,
      stepCount,
      dt: 0.01,
      elapsed: 0.01 * stepCount,
      reset,
    });
    spawned = spawnSeqBase + spawnCount;
    graph.render([]);
  };
  const sequence = async () => (await sim.readParticles(handle)).map((p) => p.seedRibbon & 0xfffff);

  // No pipeline compiles before the first await.
  step(20);
  // A reset drops what the frames before it did not get to spawn.
  step(4, true);
  graph.render([], { advances: false });
  step(0);
  step(2);
  expect(await sequence()).toEqual([]);
  await sim.ready();
  // A redraw, as of a capture, does not simulate in place of the frame that could not.
  graph.render([], { advances: false });
  expect(await sequence()).toEqual([]);
  step(3);
  expect(await sequence()).toEqual([0, 1, 2, 3, 4, 5, 6, 7, 8]);
  step(1);
  expect(await sequence()).toEqual([0, 1, 2, 3, 4, 5, 6, 7, 8, 9]);

  sim.destroy();
  session.device.destroy();
});

test("GPU particle simulation is bit-exact deterministic across independent runs for all shapes and curl noise", async () => {
  const runOnce = async () => {
    const session = await createGpuSession(navigator.gpu);
    const sim = createParticleSimulator({ session });
    await sim.ready();
    const shapes = ["point", "sphere", "hemisphere", "box", "cone", "circle", "ring"] as const;
    const handles = shapes.map(() => sim.allocate(16));
    for (let i = 0; i < shapes.length; i++) {
      const emitter = makeEmitter({
        capacity: 16,
        shape: {
          kind: shapes[i],
          radius: 0.8,
          angle: 0.6,
          thickness: 0.7,
          halfExtents: [1, 0.5, 1],
        },
        init: { lifetime: [2, 3], speed: [1, 4], size: [0.1, 0.3], rotation: [0, 6.28] },
        update: {
          gravity: [0, -2, 0],
          drag: 0.5,
          turbulence: { strength: 3.0, frequency: 1.2, scrollSpeed: 0.5 },
        },
      });
      sim.setEmitter(handles[i] as (typeof handles)[number], {
        emitter,
        world: identityWorld,
        seed: 777 + i,
        spawnCount: 8,
        spawnSeqBase: 0,
        stepCount: 1,
        dt: 1 / 60,
        elapsed: 1 / 60,
      });
    }
    await stepSim(sim);
    const results = await Promise.all(handles.map((h) => sim.readParticles(h)));
    sim.destroy();
    session.device.destroy();
    return results;
  };

  const a = await runOnce();
  const b = await runOnce();
  expect(a).toEqual(b);
  // Curl noise & shapes produce non-trivial spread in particle positions.
  const coneParticles = a[4] ?? [];
  expect(coneParticles).toHaveLength(8);
  const xs = new Set(coneParticles.map((p) => p.x.toFixed(4)));
  expect(xs.size).toBeGreaterThan(4);
});

test("GPU force fields accelerate particles by kind and volume shape", async () => {
  const session = await createGpuSession(navigator.gpu);
  const sim = createParticleSimulator({ session });
  await sim.ready();

  const emitter = makeEmitter({
    capacity: 16,
    shape: { kind: "point" },
    init: { lifetime: [2, 2], speed: [0, 0] },
  });
  const handle = sim.allocate(16);
  const fields: ParticleForceFieldInput[] = [
    {
      kind: "wind",
      shape: "global",
      position: [0, 0, 0],
      direction: [1, 0, 0],
      halfExtents: [1, 1, 1],
      strength: 20,
      radius: 10,
      falloff: 1,
      frequency: 1,
    },
    {
      kind: "attractor",
      shape: "sphere",
      position: [0, 5, 0],
      direction: [0, 1, 0],
      halfExtents: [1, 1, 1],
      strength: 10,
      radius: 20,
      falloff: 0,
      frequency: 1,
    },
  ];
  sim.setForceFields(fields);
  sim.setEmitter(handle, {
    emitter,
    world: identityWorld,
    seed: 1,
    spawnCount: 4,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.1,
    elapsed: 0.1,
  });
  await stepSim(sim);

  const particles = await sim.readParticles(handle);
  expect(particles).toHaveLength(4);
  for (const p of particles) {
    // Wind +20 along +X (vx ~ 2.0) and attractor +10 toward (0,5,0) (vy ~ 1.0).
    expect(p.vx).toBeCloseTo(2.0, 3);
    expect(p.vy).toBeCloseTo(1.0, 3);
  }

  sim.destroy();
  session.device.destroy();
});

test("plane collision bounces particles and same-frame sub-emitters fire on death and collision", async () => {
  const session = await createGpuSession(navigator.gpu);
  const sim = createParticleSimulator({ session });
  await sim.ready();

  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "parent",
        capacity: 16,
        shape: { kind: "point", offset: [0, 0.2, 0] },
        init: { lifetime: [0.15, 0.15], speed: [0, 0], velocityBias: [0, -10, 0] },
        update: {
          collision: {
            mode: "plane",
            planeNormal: [0, 1, 0],
            planeDistance: 0,
            bounce: 0.8,
            friction: 0,
            killOnHit: false,
          },
        },
      },
      {
        name: "on_col_sparks",
        capacity: 32,
        spawn: {
          rate: 0,
          subEmitter: {
            source: 0,
            trigger: "onCollision",
            count: 3,
            inheritVelocity: 0.2,
            inheritColor: true,
          },
        },
        init: { lifetime: [1, 1], speed: [1, 2] },
      },
      {
        name: "on_death_smoke",
        capacity: 32,
        spawn: {
          rate: 0,
          subEmitter: {
            source: 0,
            trigger: "onDeath",
            count: 2,
            inheritVelocity: 0,
            inheritColor: false,
          },
        },
        init: { lifetime: [1, 1], speed: [0.5, 1] },
      },
    ],
  });

  const hParent = sim.allocate(16);
  const hCol = sim.allocate(32);
  const hDeath = sim.allocate(32);
  const children = [
    { childHandle: hCol, trigger: "onCollision" as const, count: 3 },
    { childHandle: hDeath, trigger: "onDeath" as const, count: 2 },
  ];

  // Step 1 (dt = 0.1): parent spawns 2 particles at y=0.2 moving at vy=-10 -> hits y=0 plane,
  // bounces upward (vy > 0), and spawns 2 * 3 = 6 collision child particles in the SAME frame!
  const [em0, em1, em2] = effect.emitters as [VfxEmitter, VfxEmitter, VfxEmitter];
  sim.setEmitter(hParent, {
    emitter: em0,
    world: identityWorld,
    seed: 10,
    spawnCount: 2,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.1,
    elapsed: 0.1,
    children,
  });
  sim.setEmitter(hCol, {
    emitter: em1,
    world: identityWorld,
    seed: 20,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.1,
    elapsed: 0.1,
  });
  sim.setEmitter(hDeath, {
    emitter: em2,
    world: identityWorld,
    seed: 30,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.1,
    elapsed: 0.1,
  });
  await stepSim(sim);

  const parentAfterHit = await sim.readParticles(hParent);
  expect(parentAfterHit).toHaveLength(2);
  expect(parentAfterHit[0]?.vy).toBeGreaterThan(5);
  expect(parentAfterHit[0]?.y).toBeGreaterThanOrEqual(-1e-4);

  const colAfterHit = await sim.readCounters(hCol);
  expect(colAfterHit.alive).toBe(6);

  // Step 2 (dt = 0.1): parent age reaches 0.2 >= 0.15 -> dies and spawns 2 * 2 = 4 death children!
  sim.setEmitter(hParent, {
    emitter: em0,
    world: identityWorld,
    seed: 10,
    spawnCount: 0,
    spawnSeqBase: 2,
    stepCount: 2,
    dt: 0.1,
    elapsed: 0.2,
    children,
  });
  sim.setEmitter(hCol, {
    emitter: em1,
    world: identityWorld,
    seed: 20,
    spawnCount: 0,
    spawnSeqBase: 6,
    stepCount: 2,
    dt: 0.1,
    elapsed: 0.2,
  });
  sim.setEmitter(hDeath, {
    emitter: em2,
    world: identityWorld,
    seed: 30,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 2,
    dt: 0.1,
    elapsed: 0.2,
  });
  await stepSim(sim);

  expect((await sim.readCounters(hParent)).alive).toBe(0);
  expect((await sim.readCounters(hDeath)).alive).toBe(4);

  sim.destroy();
  session.device.destroy();
});

test("Global SDF collision bounces particles against scene geometry", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm-srgb", size: 64, layers: 1 },
    bindGroup: 1,
  });
  const textures = new TextureTable(pages.white);
  const materials = new MaterialTable({
    models: [pbrShadingModel],
    passes: [{ id: "icicle.opaque" }],
    textures,
  });
  const matSlot = materials.add(readMaterial({ shadingModel: "icicle.pbr@2" }, [pbrShadingModel]));
  const instances = new InstancePool();
  const meshSdf = new MeshSdfPool(session);

  // Analytical solid box SDF covering [-4, 4] x [-1, 0] x [-4, 4] (top surface at y = 0).
  const sdfId = meshSdf.add(null, [-4, -1, -4, 4, 0, 4]);
  const instSlot = instances.allocate(1, 1);
  instances.write(instSlot, {
    world: new Float32Array(identityWorld),
    bounds: [0, -0.5, 0, 6],
    firstCluster: 0,
    clusterCount: 1,
    material: matSlot,
    flags: 0,
    deformVertexBase: 0,
    staticVertexBase: 0,
    instanceData: 0,
    sdfId,
  });

  const globalSdf = createGlobalSdf({
    session,
    instances,
    meshSdf,
    materials,
    pages,
    textures,
    cascadeCount: 1,
    resolution: 32,
    cascadeRadii: [6],
  });
  globalSdf.update({ cameraPos: [0, 0, 0] });
  await globalSdf.ready();

  const sim = createParticleSimulator({ session });
  await sim.ready();
  const emitter = makeEmitter({
    capacity: 16,
    shape: { kind: "point", offset: [0, 0.3, 0] },
    init: { lifetime: [2, 2], speed: [0, 0], velocityBias: [0, -8, 0] },
    update: {
      collision: { mode: "globalSdf", bounce: 0.75, friction: 0, thickness: 0.15 },
    },
  });
  const handle = sim.allocate(16);
  sim.setEmitter(handle, {
    emitter,
    world: identityWorld,
    seed: 55,
    spawnCount: 3,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.08,
    elapsed: 0.08,
  });

  await stepSim(sim, [globalSdfFeature(globalSdf)]);
  const after = await sim.readParticles(handle);
  expect(after).toHaveLength(3);
  // Falling from y=0.3 at vy=-8 for dt=0.08 reaches y=-0.34 inside slab -> SDF reflects upward!
  for (const p of after) {
    expect(p.vy).toBeGreaterThan(2);
    expect(p.y).toBeGreaterThan(-0.15);
  }

  sim.destroy();
  globalSdf.destroy();
  session.device.destroy();
});

test("dynamic arena growth and free-slot reuse preserve live particles", async () => {
  const session = await createGpuSession(navigator.gpu);
  const sim = createParticleSimulator({ session, initialParticleCapacity: 32, initialEmitters: 2 });
  await sim.ready();

  const e1 = makeEmitter({ capacity: 16, init: { lifetime: [5, 5], speed: [0, 0] } });
  const h1 = sim.allocate(16);
  sim.setEmitter(h1, {
    emitter: e1,
    world: identityWorld,
    seed: 1,
    spawnCount: 5,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.1,
    elapsed: 0.1,
  });
  await stepSim(sim);
  expect((await sim.readCounters(h1)).alive).toBe(5);

  // Trigger arena growth beyond both initialParticleCapacity (32) and initialEmitters (2).
  const h2 = sim.allocate(32);
  const h3 = sim.allocate(32);
  sim.setEmitter(h1, {
    emitter: e1,
    world: identityWorld,
    seed: 1,
    spawnCount: 0,
    spawnSeqBase: 5,
    stepCount: 2,
    dt: 0.1,
    elapsed: 0.2,
  });
  sim.setEmitter(h2, {
    emitter: makeEmitter({ capacity: 32, init: { lifetime: [5, 5], speed: [0, 0] } }),
    world: identityWorld,
    seed: 2,
    spawnCount: 10,
    spawnSeqBase: 0,
    stepCount: 2,
    dt: 0.1,
    elapsed: 0.2,
  });
  sim.setEmitter(h3, {
    emitter: makeEmitter({ capacity: 32, init: { lifetime: [5, 5], speed: [0, 0] } }),
    world: identityWorld,
    seed: 3,
    spawnCount: 7,
    spawnSeqBase: 0,
    stepCount: 2,
    dt: 0.1,
    elapsed: 0.2,
  });
  await stepSim(sim);

  expect((await sim.readCounters(h1)).alive).toBe(5);
  expect((await sim.readCounters(h2)).alive).toBe(10);
  expect((await sim.readCounters(h3)).alive).toBe(7);

  // Free h2 and reallocate into its reclaimed space.
  sim.free(h2);
  const h4 = sim.allocate(32);
  expect(h4.emitterSlot).toBe(h2.emitterSlot);

  sim.destroy();
  session.device.destroy();
});

test("the arena doubles within its Residency Budget, then grows to just what is needed, then refuses, losing nothing", async () => {
  const session = await createGpuSession(navigator.gpu);
  // 64 particles and 8 Emitters take 111360 bytes; 36 particles more, of 76 bytes each, fill the budget.
  const sim = createParticleSimulator({
    session,
    initialParticleCapacity: 64,
    initialEmitters: 8,
    budget: 114_096,
  });
  const a = sim.allocate(60);
  const b = sim.allocate(40);
  expect([a.particleBase, b.particleBase]).toEqual([0, 60]);
  expect(sim.particlesBuffer.size).toBe(100 * 64);

  const refused = () => sim.allocate(1);
  expect(refused).toThrow(RangeError);
  expect(refused).toThrow(
    "The particle arena needs 114172 bytes, more than its Residency Budget of 114096.",
  );
  expect([sim.activeEmitterCount, sim.totalAllocatedCapacity]).toEqual([2, 100]);

  sim.free(a);
  expect(sim.allocate(30)).toEqual({ emitterSlot: 0, particleBase: 0, capacity: 30 });
  expect(sim.allocate(30)).toEqual({ emitterSlot: 2, particleBase: 30, capacity: 30 });
  sim.destroy();
  session.device.destroy();
});

test("a capacity past what the device allows a storage buffer is refused before any buffer is made", async () => {
  const session = await createGpuSession(navigator.gpu);
  const sim = createParticleSimulator({ session });
  session.device.pushErrorScope("validation");
  session.device.pushErrorScope("out-of-memory");
  const before = [sim.particlesBuffer, sim.countersBuffer];
  expect(() => sim.allocate(2 ** 40)).toThrow(
    /^The particle arena needs \d+ bytes, more than the \d+ the device allows a storage buffer\.$/,
  );
  expect([sim.particlesBuffer, sim.countersBuffer]).toEqual(before);
  expect(sim.activeEmitterCount).toBe(0);
  expect(await session.device.popErrorScope()).toBeNull();
  expect(await session.device.popErrorScope()).toBeNull();
  sim.destroy();
  session.device.destroy();
});
