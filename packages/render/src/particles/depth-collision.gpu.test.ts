import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  SceneId,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { createGpuSession, createRenderGraph, type RenderPath } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { type CameraView, camera3d, projectionMatrix } from "../extract/camera.ts";
import { ParticleRuntime } from "../extract/particles.ts";
import { ParticleSystem } from "../extract/particles-ecs.ts";
import { RenderPlugins } from "../extract/render-plugins.ts";
import { defaultLighting } from "../extract/scene-lighting.ts";
import { compositeFeature } from "../features/composite.ts";
import { createForwardPlus, forwardPlusPath } from "../forward-plus/forward-plus.ts";
import { pbrShadingModel } from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { createParticleRenderer, depthCameraFromView } from "./render.ts";
import { createParticleSimulator } from "./sim.ts";
import { readVfxEffect, type VfxEmitter } from "./vfx-asset.ts";

const identityWorld = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0] as const;

function makeWallMesh(half = 4): MeshData {
  const s = half;
  const positions = new Float32Array([-s, -s, 0, s, -s, 0, s, s, 0, -s, s, 0]);
  const normals = new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat());
  const attributes = new Uint32Array(12);
  for (let i = 0; i < 4; i++) {
    new Float32Array(attributes.buffer, i * 12, 2).set([
      i === 1 || i === 2 ? 1 : 0,
      i >= 2 ? 1 : 0,
    ]);
    attributes[i * 3 + 2] = 0xffffffff;
  }
  return {
    bounds: new Float32Array([-s, -s, -0.01, s, s, 0.01]),
    sections: [{ firstCluster: 0, clusterCount: 1, leafClusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 4, 2]),
    clusterBounds: new Float32Array([0, 0, 0, s * 1.5, 0, 0, 1, -1]),
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
    positions,
    normals,
    attributes,
  };
}

function makeCamera(target: GPUTexture, path: RenderPath, z = 4): CameraView {
  return {
    id: "main",
    camera: 1,
    window: "main",
    order: 0,
    path,
    target,
    viewport: [0, 0, target.width, target.height],
    clearColor: [0, 0, 0, 1],
    layers: 1,
    projection: projectionMatrix(
      {
        kind: "perspective",
        fovY: Math.PI / 3,
        near: 0.1,
        far: 100,
        scaling: "fixedHeight",
        pixelsPerUnit: 100,
        height: 10,
        matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
      },
      target.width,
      target.height,
    ),
    transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, z],
  };
}

async function createDepthScene(options: { wallZ?: number; size?: number } = {}) {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const size = options.size ?? 64;
  let target = session.createTexture({
    label: "depth collision test target",
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm-srgb", size: 64, layers: 1 },
    bindGroup: 1,
  });
  const textures = new TextureTable(pages.white);
  const geometry = new GeometryPool(session);
  const instances = new InstancePool();

  const path: RenderPath = {
    ...forwardPlusPath,
    features: [
      "icicle.cull",
      "icicle.shadow",
      "icicle.prepass",
      "icicle.opaque",
      "icicle.wireframe",
      "icicle.outline",
      "icicle.particles.render",
      "icicle.tonemap",
    ],
  };
  let view = makeCamera(target, path, 4);
  const views = { views: [view] };
  const fp = createForwardPlus({
    session,
    models: [pbrShadingModel],
    geometry,
    instances,
    textures,
    pages,
    views,
    frame: { lighting: defaultLighting, time: 0 },
  });

  if (options.wallZ !== undefined) {
    const wallMesh = geometry.add(makeWallMesh(4));
    const matSlot = fp.materials.add(
      readMaterial(
        { shadingModel: "icicle.pbr@2", params: { baseColorFactor: [0.5, 0.5, 0.5, 1] } },
        [pbrShadingModel],
      ),
    );
    const slot = instances.allocate(1, 1);
    const sec = wallMesh.sections[0];
    if (!sec) throw new Error("missing wall section");
    instances.write(slot, {
      world: new Float32Array([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, options.wallZ]),
      bounds: [0, 0, 0, 6],
      firstCluster: sec.firstCluster,
      clusterCount: sec.clusterCount,
      material: matSlot,
      flags: 0,
      deformVertexBase: wallMesh.vertexBase,
      staticVertexBase: wallMesh.staticVertexBase,
      instanceData: 0,
    });
  }

  const sim = createParticleSimulator({ session });
  const pr = createParticleRenderer({
    session,
    simulator: sim,
    pages,
    textures,
    geometry,
    views: {},
    frame: { lighting: defaultLighting },
  });
  const comp = compositeFeature(session);
  const graph = createRenderGraph(session, {
    features: [sim.feature, ...fp.features, pr.renderFeature, comp],
  });

  async function renderFrame(views: readonly CameraView[] = [view], advances = true) {
    device.pushErrorScope("validation");
    sim.setDepthHistoryCamera(depthCameraFromView(view));
    graph.render(views, { advances });
    const err = await device.popErrorScope();
    if (err) throw new Error(`WebGPU validation error: ${err.message}`);
    await device.queue.onSubmittedWorkDone();
    return graph.snapshot();
  }

  function resize(nextSize: number) {
    target.destroy();
    target = session.createTexture({
      label: `depth collision test target ${nextSize}`,
      size: [nextSize, nextSize],
      format: "rgba8unorm",
      usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    });
    view = makeCamera(target, path, 4);
    views.views = [view];
  }

  async function ready() {
    await Promise.all([fp.ready(), sim.ready(), pr.ready(), session.pipelines.ready()]);
  }

  function destroy() {
    pr.destroy();
    sim.destroy();
    target.destroy();
    device.destroy();
  }

  return { session, sim, pr, graph, renderFrame, resize, ready, destroy };
}

test("depthBuffer collision bounces particles off previous-frame opaque geometry, fires onCollision sub-emitters, and supports killOnHit", async () => {
  const scene = await createDepthScene({ wallZ: 0 });
  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "bouncer",
        capacity: 16,
        shape: { kind: "point", offset: [0, 0, 0.25] },
        init: { lifetime: [3, 3], speed: [0, 0], velocityBias: [0, 0, -6], size: [0.1, 0.1] },
        update: {
          collision: {
            mode: "depthBuffer",
            bounce: 0.8,
            friction: 0,
            thickness: 0.08,
            killOnHit: false,
          },
        },
        render: { mode: "billboard", blend: "premultiplied" },
      },
      {
        name: "sparks",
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
        init: { lifetime: [1, 1], speed: [0.5, 1.0], size: [0.05, 0.05] },
        render: { mode: "billboard", blend: "additive" },
      },
      {
        name: "killer",
        capacity: 16,
        shape: { kind: "point", offset: [0.2, 0, 0.25] },
        init: { lifetime: [3, 3], speed: [0, 0], velocityBias: [0, 0, -6], size: [0.1, 0.1] },
        update: {
          collision: {
            mode: "depthBuffer",
            bounce: 0.5,
            friction: 0,
            thickness: 0.08,
            killOnHit: true,
          },
        },
        render: { mode: "billboard", blend: "premultiplied" },
      },
    ],
  });

  const [emBounce, emSparks, emKill] = effect.emitters as [VfxEmitter, VfxEmitter, VfxEmitter];
  const hBounce = scene.sim.allocate(16);
  const hSparks = scene.sim.allocate(32);
  const hKill = scene.sim.allocate(16);
  const children = [{ childHandle: hSparks, trigger: "onCollision" as const, count: 3 }];

  scene.pr.setDraws([
    { handle: hBounce, renderMode: "billboard", blendMode: "premultiplied" },
    { handle: hSparks, renderMode: "billboard", blendMode: "additive" },
    { handle: hKill, renderMode: "billboard", blendMode: "premultiplied" },
  ]);

  // Frame 0: warm up pipelines and capture initial scene depth history (no prior history yet).
  scene.sim.setEmitter(hBounce, {
    emitter: emBounce,
    world: identityWorld,
    seed: 1,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 0,
    dt: 0,
    elapsed: 0,
    children,
  });
  scene.sim.setEmitter(hSparks, {
    emitter: emSparks,
    world: identityWorld,
    seed: 2,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 0,
    dt: 0,
    elapsed: 0,
  });
  scene.sim.setEmitter(hKill, {
    emitter: emKill,
    world: identityWorld,
    seed: 3,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 0,
    dt: 0,
    elapsed: 0,
  });
  await scene.renderFrame();
  await scene.ready();
  const snapWarm = await scene.renderFrame();
  expect(
    snapWarm.passes.some((p) => p.id.endsWith("/particles.depthHistory") && p.culled === null),
  ).toBe(true);

  // Frame 1: spawn 2 bouncers and 2 killers at z=0.25 moving at vz=-6 with dt=0.06 -> hits wall at z=0!
  scene.sim.setEmitter(hBounce, {
    emitter: emBounce,
    world: identityWorld,
    seed: 1,
    spawnCount: 2,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.06,
    elapsed: 0.06,
    children,
  });
  scene.sim.setEmitter(hSparks, {
    emitter: emSparks,
    world: identityWorld,
    seed: 2,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.06,
    elapsed: 0.06,
  });
  scene.sim.setEmitter(hKill, {
    emitter: emKill,
    world: identityWorld,
    seed: 3,
    spawnCount: 2,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.06,
    elapsed: 0.06,
  });
  await scene.renderFrame();

  const bounced = await scene.sim.readParticles(hBounce);
  expect(bounced).toHaveLength(2);
  for (const p of bounced) {
    // Wall faces +Z: reflected velocity must point along +Z (~ +4.8) and position pushed in front of z=0.
    expect(p.vz).toBeGreaterThan(3.5);
    expect(p.z).toBeGreaterThan(-0.02);
  }

  // onCollision sub-emitter spawned 2 * 3 = 6 child sparks at impact!
  const sparkCounters = await scene.sim.readCounters(hSparks);
  expect(sparkCounters.alive).toBe(6);

  // killOnHit emitter killed both particles upon impact with the depth wall.
  const killCounters = await scene.sim.readCounters(hKill);
  expect(killCounters.alive).toBe(0);

  scene.destroy();
});

test("depthBuffer collision ignores particles far behind foreground occluders outside thickness tolerance", async () => {
  const scene = await createDepthScene({ wallZ: 0 });
  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "behind",
        capacity: 8,
        shape: { kind: "point", offset: [0, 0, -2.0] },
        init: { lifetime: [3, 3], speed: [0, 0], velocityBias: [0, 0, -2], size: [0.1, 0.1] },
        update: {
          collision: {
            mode: "depthBuffer",
            bounce: 1.0,
            friction: 0,
            thickness: 0.08,
            killOnHit: false,
          },
        },
        render: { mode: "billboard", blend: "premultiplied" },
      },
    ],
  });
  const em = effect.emitters[0] as VfxEmitter;
  const h = scene.sim.allocate(8);
  scene.pr.setDraws([{ handle: h, renderMode: "billboard", blendMode: "premultiplied" }]);

  // Warm up + populate depth history with wall at z=0.
  scene.sim.setEmitter(h, {
    emitter: em,
    world: identityWorld,
    seed: 9,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 0,
    dt: 0,
    elapsed: 0,
  });
  await scene.renderFrame();
  await scene.ready();
  await scene.renderFrame();

  // Particle starts at z=-2.0 (2m behind wall at z=0) moving along -Z -> must NOT falsely snag.
  scene.sim.setEmitter(h, {
    emitter: em,
    world: identityWorld,
    seed: 9,
    spawnCount: 2,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.05,
    elapsed: 0.05,
  });
  await scene.renderFrame();

  const parts = await scene.sim.readParticles(h);
  expect(parts).toHaveLength(2);
  for (const p of parts) {
    expect(p.vz).toBeCloseTo(-2, 3);
    expect(p.z).toBeCloseTo(-2.1, 3);
  }

  scene.destroy();
});

test("depthBuffer collision handles frame 0, non-sim redraws, resize, and zero-overhead when inactive", async () => {
  const scene = await createDepthScene({ wallZ: 0, size: 32 });
  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "col",
        capacity: 8,
        shape: { kind: "point", offset: [0, 0, 0.2] },
        init: { lifetime: [5, 5], speed: [0, 0], velocityBias: [0, 0, -6], size: [0.1, 0.1] },
        update: {
          collision: { mode: "depthBuffer", bounce: 0.9, friction: 0, thickness: 0.08 },
        },
        render: { mode: "billboard", blend: "premultiplied" },
      },
    ],
  });
  const em = effect.emitters[0] as VfxEmitter;
  const h = scene.sim.allocate(8);
  scene.pr.setDraws([{ handle: h, renderMode: "billboard", blendMode: "premultiplied" }]);

  // Frame 0 (no prior depth history): particle passes without crashing or colliding against zeroed texture.
  scene.sim.setEmitter(h, {
    emitter: em,
    world: identityWorld,
    seed: 1,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 0,
    dt: 0,
    elapsed: 0,
  });
  await scene.renderFrame();
  await scene.ready();

  // Resize target: next sim step must safely mark history invalid (no validation error, no false hit),
  // then the following step after depth history settles at the new size collides cleanly.
  scene.resize(48);
  scene.sim.setEmitter(h, {
    emitter: em,
    world: identityWorld,
    seed: 1,
    spawnCount: 1,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.05,
    elapsed: 0.05,
  });
  await scene.renderFrame();
  const afterResizeFirst = await scene.sim.readParticles(h);
  // First step right after resize had invalid previous depth -> did not collide yet (vz remains -6).
  expect(afterResizeFirst[0]?.vz).toBeCloseTo(-6, 3);

  // A redraw, with the View or of a Window without it, must not touch the history.
  await scene.renderFrame(undefined, false);
  await scene.renderFrame([], false);

  // Next sim step spawns a fresh particle at z=0.2 moving toward wall -> uses preserved 48x48 depth history!
  scene.sim.setEmitter(h, {
    emitter: em,
    world: identityWorld,
    seed: 2,
    spawnCount: 1,
    spawnSeqBase: 1,
    stepCount: 2,
    dt: 0.06,
    elapsed: 0.11,
  });
  await scene.renderFrame();
  const afterRedraw = await scene.sim.readParticles(h);
  const newest = afterRedraw[afterRedraw.length - 1];
  expect(newest?.vz).toBeGreaterThan(3.5);

  // Switching to collision mode "none" removes the depth history copy pass completely.
  const noColEm = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "plain",
        capacity: 8,
        update: { collision: { mode: "none" } },
      },
    ],
  }).emitters[0] as VfxEmitter;
  scene.sim.setEmitter(h, {
    emitter: noColEm,
    world: identityWorld,
    seed: 3,
    spawnCount: 0,
    spawnSeqBase: 2,
    stepCount: 3,
    dt: 0.016,
    elapsed: 0.126,
  });
  const snapNoCol = await scene.renderFrame();
  expect(snapNoCol.passes.some((p) => p.id.endsWith("/particles.depthHistory"))).toBe(false);

  scene.destroy();
});

test("ParticlePlugin wires primary 3D View depth history on Visibility Buffer path", async () => {
  const vfxToml = `
format = "icicle.vfx@1"
[[emitters]]
name = "depth_sparks"
capacity = 32
[emitters.spawn]
rate = 0.0
[[emitters.spawn.bursts]]
time = 0.0
count = 2
cycles = 1
interval = 0.0
[emitters.init]
lifetime = [4.0, 4.0]
speed = [0.0, 0.0]
size = [0.2, 0.2]
[emitters.update.collision]
mode = "depthBuffer"
bounce = 0.7
thickness = 0.06
[emitters.render]
mode = "billboard"
blend = "premultiplied"
`;
  const source = memoryAssetSource("acme.files", { "vfx/dc.vfx.toml": vfxToml });
  const game = definePlugin({ name: "acme", requires: [RenderPlugins], register: [source] });
  const app = createApp({
    plugins: [InspectionPlugin, game],
    mode: "play",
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
  const client = createInspectionClient(serveInspection(app));

  const vfxHandle = app.assets.load("icicle.vfx:vfx/dc.vfx.toml");
  await app.assets.settled();
  app.world.spawn(...camera3d({ path: "icicle.visibilityBuffer", clearColor: [0, 0, 0, 1] }), [
    Transform,
    { translation: [0, 0, 4] },
  ]);
  app.world.spawn(
    [SceneId, "dc-fx"],
    [Transform, { translation: [0, 0, 0] }],
    [ParticleSystem, { effect: vfxHandle, seed: 42 }],
  );

  app.step(0);
  await client.call("render.ready");
  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);

  const snap = await client.call("render.graph_snapshot");
  expect(
    snap.passes.some((p) => p.id.endsWith("/particles.depthHistory") && p.culled === null),
  ).toBe(true);
  // Redraw via render.screenshot preserves depth history without error.
  const shot = await client.call("render.screenshot", { name: "vb-depth-col" });
  expect(shot.pixelHash).toMatch(/^[0-9a-f]+$/);
  expect(app.world.resource(ParticleRuntime)?.simulator.depthHistoryTarget).toBeDefined();

  await app.dispose();
});

test("depthBuffer collision bounces particles off a grazing-angle floor without tunneling", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const target = session.createTexture({
    label: "grazing floor target",
    size: [64, 64],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm-srgb", size: 64, layers: 1 },
    bindGroup: 1,
  });
  const textures = new TextureTable(pages.white);
  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  const path: RenderPath = {
    ...forwardPlusPath,
    features: [
      "icicle.cull",
      "icicle.shadow",
      "icicle.prepass",
      "icicle.opaque",
      "icicle.wireframe",
      "icicle.outline",
      "icicle.particles.render",
      "icicle.tonemap",
    ],
  };

  // Camera at (0, 1.5, 6) looking slightly downward (~14 deg) at a horizontal y = 0 floor.
  const pitch = -0.24;
  const cp = Math.cos(pitch);
  const sp = Math.sin(pitch);
  const view: CameraView = {
    ...makeCamera(target, path, 6),
    transform: [1, 0, 0, 0, 0, cp, -sp, 1.5, 0, sp, cp, 6],
  };
  const views = { views: [view] };
  const fp = createForwardPlus({
    session,
    models: [pbrShadingModel],
    geometry,
    instances,
    textures,
    pages,
    views,
    frame: { lighting: defaultLighting, time: 0 },
  });

  // Horizontal floor quad at y = 0 covering [-6, 6] x [-6, 6].
  const s = 6;
  const floorMesh = geometry.add({
    bounds: new Float32Array([-s, -0.01, -s, s, 0.01, s]),
    sections: [{ firstCluster: 0, clusterCount: 1, leafClusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 4, 2]),
    clusterBounds: new Float32Array([0, 0, 0, s * 1.5, 0, 0, 1, -1]),
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 2, 1, 0, 3, 2]),
    positions: new Float32Array([-s, 0, -s, s, 0, -s, s, 0, s, -s, 0, s]),
    normals: new Float32Array(Array.from({ length: 4 }, () => [0, 1, 0, 1, 0, 0, 1]).flat()),
    attributes: new Uint32Array(12).fill(0xffffffff),
  });
  const matSlot = fp.materials.add(
    readMaterial(
      { shadingModel: "icicle.pbr@2", params: { baseColorFactor: [0.5, 0.5, 0.5, 1] } },
      [pbrShadingModel],
    ),
  );
  const sec = floorMesh.sections[0];
  if (!sec) throw new Error("missing floor section");
  instances.write(instances.allocate(1, 1), {
    world: new Float32Array(identityWorld),
    bounds: [0, 0, 0, 9],
    firstCluster: sec.firstCluster,
    clusterCount: sec.clusterCount,
    material: matSlot,
    flags: 0,
    deformVertexBase: floorMesh.vertexBase,
    staticVertexBase: floorMesh.staticVertexBase,
    instanceData: 0,
  });

  const sim = createParticleSimulator({ session });
  const pr = createParticleRenderer({
    session,
    simulator: sim,
    pages,
    textures,
    geometry,
    views: {},
    frame: { lighting: defaultLighting },
  });
  const comp = compositeFeature(session);
  const graph = createRenderGraph(session, {
    features: [sim.feature, ...fp.features, pr.renderFeature, comp],
  });

  const em = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "floor_drop",
        capacity: 8,
        shape: { kind: "point", offset: [0, 0.1, 0] },
        init: { lifetime: [3, 3], speed: [0, 0], velocityBias: [0, -6, 0], size: [0.1, 0.1] },
        update: {
          collision: { mode: "depthBuffer", bounce: 0.8, friction: 0, thickness: 0.06 },
        },
      },
    ],
  }).emitters[0] as VfxEmitter;
  const h = sim.allocate(8);
  pr.setDraws([{ handle: h, renderMode: "billboard", blendMode: "premultiplied" }]);

  const step = async (spawnCount: number, dt: number, stepCount: number) => {
    sim.setEmitter(h, {
      emitter: em,
      world: identityWorld,
      seed: 7,
      spawnCount,
      spawnSeqBase: 0,
      stepCount,
      dt,
      elapsed: stepCount * dt,
    });
    sim.setDepthHistoryCamera(depthCameraFromView(view));
    graph.render([view]);
    await device.queue.onSubmittedWorkDone();
  };

  await step(0, 0, 0);
  await Promise.all([fp.ready(), sim.ready(), pr.ready(), session.pipelines.ready()]);
  await step(0, 0, 0);

  // Drop from y=0.1 at vy=-6 for dt=0.05 (reaches y=-0.2): grazing ray penetration (~0.73m) exceeds
  // step length (0.36m), but normal-space penetration (0.2m) is within thin-shell sweep -> bounces!
  await step(2, 0.05, 1);
  const after = await sim.readParticles(h);
  expect(after).toHaveLength(2);
  for (const p of after) {
    expect(p.vy).toBeGreaterThan(3.5);
    expect(p.y).toBeGreaterThan(-0.02);
  }

  pr.destroy();
  sim.destroy();
  target.destroy();
  device.destroy();
});
