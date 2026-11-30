import { createGpuSession, createRenderGraph, type RenderPath } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { type CameraView, projectionMatrix } from "../extract/camera.ts";
import { defaultLighting } from "../extract/scene-lighting.ts";
import { compositeFeature } from "../features/composite.ts";
import { createForwardPlus, forwardPlusPath } from "../forward-plus/forward-plus.ts";
import { pbrShadingModel } from "../forward-plus/shading-models.ts";
import { GeometryPool } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { createParticleRenderer, type ParticleDrawEntry } from "./render.ts";
import { createParticleSimulator, type ParticleEmitterHandle } from "./sim.ts";
import { createParticleBitonicSorter, SORT_ENTRY_BYTES } from "./sort.ts";
import { readVfxEffect, type VfxEmitter, type VfxSortMode } from "./vfx-asset.ts";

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

async function readCenterRgba(
  device: GPUDevice,
  texture: GPUTexture,
): Promise<[number, number, number, number]> {
  const bytesPerRow = Math.ceil((texture.width * 4) / 256) * 256;
  const buf = device.createBuffer({
    size: bytesPerRow * texture.height,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const enc = device.createCommandEncoder();
  enc.copyTextureToBuffer({ texture }, { buffer: buf, bytesPerRow }, [
    texture.width,
    texture.height,
  ]);
  device.queue.submit([enc.finish()]);
  await buf.mapAsync(GPUMapMode.READ);
  const data = new Uint8Array(buf.getMappedRange());
  const cx = Math.floor(texture.width / 2);
  const cy = Math.floor(texture.height / 2);
  const off = cy * bytesPerRow + cx * 4;
  const rgba: [number, number, number, number] = [
    data[off] as number,
    data[off + 1] as number,
    data[off + 2] as number,
    data[off + 3] as number,
  ];
  buf.unmap();
  buf.destroy();
  return rgba;
}

function makeBillboardEmitter(options: {
  name: string;
  color: [number, number, number, number];
  blend?: "alpha" | "premultiplied" | "additive";
  sortMode?: VfxSortMode;
  size?: number;
  capacity?: number;
  mode?: "billboard" | "ribbon";
}): VfxEmitter {
  return readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: options.name,
        capacity: options.capacity ?? 16,
        init: {
          lifetime: [10, 10],
          speed: [0, 0],
          size: [options.size ?? 3.5, options.size ?? 3.5],
          color: options.color,
        },
        render: {
          mode: options.mode ?? "billboard",
          blend: options.blend ?? "alpha",
          sortMode: options.sortMode ?? "byDistance",
          ...(options.mode === "ribbon"
            ? { ribbon: { width: 1.5, uvMode: "stretch", uvTileLength: 1, minVertexDistance: 0 } }
            : {}),
        },
      },
    ],
  }).emitters[0] as VfxEmitter;
}

async function createSortHarness() {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const target = session.createTexture({
    label: "sort test target",
    size: [32, 32],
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
  const view = makeCamera(target, path, 4);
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
  const sim = createParticleSimulator({ session });
  const pr = createParticleRenderer({
    session,
    simulator: sim,
    pages,
    textures,
    geometry,
    views,
    frame: { lighting: defaultLighting },
  });
  const comp = compositeFeature(session, views);
  const graph = createRenderGraph(session, {
    features: [sim.feature, ...fp.features, pr.renderFeature, comp],
  });

  async function renderFrame() {
    device.pushErrorScope("validation");
    graph.render([view]);
    const err = await device.popErrorScope();
    if (err) throw new Error(`WebGPU validation error: ${err.message}`);
    await device.queue.onSubmittedWorkDone();
    return graph.snapshot();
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

  return { session, device, target, sim, pr, view, renderFrame, ready, destroy };
}

test("byDistance sorts single alpha-blended emitter back-to-front identically regardless of spawn order", async () => {
  const runOrder = async (spawnFarFirst: boolean) => {
    const h = await createSortHarness();
    const emFar = makeBillboardEmitter({
      name: "sorted",
      color: [1, 0, 0, 1],
      blend: "alpha",
      sortMode: "byDistance",
    });
    const emNear = makeBillboardEmitter({
      name: "sorted",
      color: [0, 0, 1, 0.5],
      blend: "alpha",
      sortMode: "byDistance",
    });
    const handle = h.sim.allocate(16);
    h.pr.setDraws([
      { handle, renderMode: "billboard", blendMode: "alpha", sortMode: "byDistance" },
    ]);

    // Warm up pipelines.
    h.sim.setEmitter(handle, {
      emitter: emFar,
      world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
      seed: 1,
      spawnCount: 0,
      spawnSeqBase: 0,
      stepCount: 0,
      dt: 0,
      elapsed: 0,
    });
    await h.renderFrame();
    await h.ready();

    const first = spawnFarFirst ? { em: emFar, z: -1 } : { em: emNear, z: 1 };
    const second = spawnFarFirst ? { em: emNear, z: 1 } : { em: emFar, z: -1 };

    h.sim.setEmitter(handle, {
      emitter: first.em,
      world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, first.z],
      seed: 1,
      spawnCount: 1,
      spawnSeqBase: 0,
      stepCount: 1,
      dt: 0.016,
      elapsed: 0.016,
    });
    await h.renderFrame();

    h.sim.setEmitter(handle, {
      emitter: second.em,
      world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, second.z],
      seed: 1,
      spawnCount: 1,
      spawnSeqBase: 1,
      stepCount: 2,
      dt: 0.016,
      elapsed: 0.032,
    });
    await h.renderFrame();

    const px = await readCenterRgba(h.device, h.target);
    h.destroy();
    return px;
  };

  const farThenNear = await runOrder(true);
  const nearThenFar = await runOrder(false);

  // Both spawn orders must produce identical back-to-front compositing (50% blue over opaque red).
  expect(nearThenFar).toEqual(farThenNear);
  expect(farThenNear[0]).toBeGreaterThan(80);
  expect(farThenNear[2]).toBeGreaterThan(80);
  expect(Math.abs(farThenNear[0] - farThenNear[2])).toBeLessThan(15);
  expect(farThenNear[1]).toBeLessThan(20);
});

test("byDistance interleaves alpha and premultiplied emitters globally in one unified back-to-front batch", async () => {
  const runOrder = async (reverseDrawOrder: boolean) => {
    const h = await createSortHarness();
    const emA1 = makeBillboardEmitter({
      name: "emA",
      color: [1, 0, 0, 1],
      blend: "premultiplied",
      sortMode: "byDistance",
    });
    const emA2 = makeBillboardEmitter({
      name: "emA",
      color: [0, 0, 1, 0.5],
      blend: "premultiplied",
      sortMode: "byDistance",
    });
    const emB = makeBillboardEmitter({
      name: "emB",
      color: [0, 1, 0, 0.5],
      blend: "alpha",
      sortMode: "byDistance",
    });
    const hA = h.sim.allocate(16);
    const hB = h.sim.allocate(16);
    const drawA: ParticleDrawEntry = {
      handle: hA,
      renderMode: "billboard",
      blendMode: "premultiplied",
      sortMode: "byDistance",
    };
    const drawB: ParticleDrawEntry = {
      handle: hB,
      renderMode: "billboard",
      blendMode: "alpha",
      sortMode: "byDistance",
    };
    h.pr.setDraws(reverseDrawOrder ? [drawB, drawA] : [drawA, drawB]);

    // Warm up.
    h.sim.setEmitter(hA, {
      emitter: emA1,
      world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -2],
      seed: 1,
      spawnCount: 0,
      spawnSeqBase: 0,
      stepCount: 0,
      dt: 0,
      elapsed: 0,
    });
    h.sim.setEmitter(hB, {
      emitter: emB,
      world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -0.5],
      seed: 2,
      spawnCount: 0,
      spawnSeqBase: 0,
      stepCount: 0,
      dt: 0,
      elapsed: 0,
    });
    await h.renderFrame();
    await h.ready();

    // Step 1: Emitter A spawns far red (z=-2), Emitter B spawns middle green (z=-0.5).
    h.sim.setEmitter(hA, {
      emitter: emA1,
      world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -2],
      seed: 1,
      spawnCount: 1,
      spawnSeqBase: 0,
      stepCount: 1,
      dt: 0.016,
      elapsed: 0.016,
    });
    h.sim.setEmitter(hB, {
      emitter: emB,
      world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -0.5],
      seed: 2,
      spawnCount: 1,
      spawnSeqBase: 0,
      stepCount: 1,
      dt: 0.016,
      elapsed: 0.016,
    });
    await h.renderFrame();

    // Step 2: Emitter A spawns near blue (z=+1) — interleaved in front of Emitter B's green!
    h.sim.setEmitter(hA, {
      emitter: emA2,
      world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 1],
      seed: 1,
      spawnCount: 1,
      spawnSeqBase: 1,
      stepCount: 2,
      dt: 0.016,
      elapsed: 0.032,
    });
    h.sim.setEmitter(hB, {
      emitter: emB,
      world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -0.5],
      seed: 2,
      spawnCount: 0,
      spawnSeqBase: 1,
      stepCount: 2,
      dt: 0.016,
      elapsed: 0.032,
    });
    await h.renderFrame();

    const px = await readCenterRgba(h.device, h.target);
    const draws = h.pr.drawsLastFrame;
    h.destroy();
    return { px, draws };
  };

  const ab = await runOrder(false);
  const ba = await runOrder(true);

  // Unified cross-emitter batch issues 1 draw call and produces identical pixels for [A,B] and [B,A].
  expect(ab.draws).toBe(1);
  expect(ba.draws).toBe(1);
  expect(ba.px).toEqual(ab.px);

  // Back-to-front: red(1) -> green(0.5) -> blue(0.5) => linear (0.25, 0.25, 0.5).
  // Blue dominates, and red & green are equal and visibly present.
  expect(ab.px[2]).toBeGreaterThan(ab.px[0] + 20);
  expect(ab.px[2]).toBeGreaterThan(ab.px[1] + 20);
  expect(ab.px[1]).toBeGreaterThan(50);
  expect(Math.abs(ab.px[0] - ab.px[1])).toBeLessThan(15);
});

test("GPU bitonic sort orders > 512 (1024) particles strictly non-increasing by camera distance", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const sim = createParticleSimulator({ session, initialParticleCapacity: 2048 });
  const sorter = createParticleBitonicSorter(session);
  await Promise.all([sim.ready(), sorter.ready()]);

  const count = 1024;
  const emitter = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "many",
        capacity: count,
        shape: { kind: "box", halfExtents: [0.5, 0.5, 10.0] },
        init: { lifetime: [5, 5], speed: [0, 0] },
        render: { mode: "billboard", blend: "alpha", sortMode: "byDistance" },
      },
    ],
  }).emitters[0] as VfxEmitter;
  const handle: ParticleEmitterHandle = sim.allocate(count);
  sim.setEmitter(handle, {
    emitter,
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    seed: 12345,
    spawnCount: count,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.016,
    elapsed: 0.016,
  });

  const staging = device.createBuffer({
    label: "sort readback",
    size: count * SORT_ENTRY_BYTES,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const camPos: readonly [number, number, number] = [0, 0, 20];

  const sortTestFeature = {
    id: "test.sortReadback",
    scope: "frame" as const,
    after: ["icicle.particles.simulate"],
    setup(graph: Parameters<typeof sim.feature.setup>[0]) {
      const particles = graph.published("icicle.particlePool");
      const lists = graph.published("icicle.particleLists");
      const configs = graph.published("icicle.particleConfigs");
      const counters = graph.published("icicle.particleCounters");
      const res = sorter.encode(
        graph,
        "test.sort",
        [
          {
            emitters: [{ emitterSlot: handle.emitterSlot, capacity: count }],
            sortMode: "byDistance",
            vertexCount: 6,
            clusterCount: 1,
          },
        ],
        { cameraPos: camPos, cameraForward: [0, 0, -1], isOrtho: false },
        { particles, lists, configs, counters },
      );
      if (!res) throw new Error("expected sort result");
      const dst = graph.importBuffer("readback", staging);
      graph.output(dst);
      graph.copyPass(
        "test.copySort",
        {
          reads: [[res.sortEntries, "copy-src"]],
          writes: [[dst, "copy-dst"]],
        },
        (enc, resources) => {
          enc.copyBufferToBuffer(
            resources.buffer(res.sortEntries),
            0,
            resources.buffer(dst),
            0,
            count * SORT_ENTRY_BYTES,
          );
        },
      );
    },
  };

  device.pushErrorScope("validation");
  const graph = createRenderGraph(session, { features: [sim.feature, sortTestFeature] });
  graph.render([]);
  const err = await device.popErrorScope();
  if (err) throw new Error(`WebGPU validation error: ${err.message}`);
  await device.queue.onSubmittedWorkDone();

  // Read back sorted entries and raw particle positions by slot.
  await staging.mapAsync(GPUMapMode.READ);
  const entries = new Uint32Array(staging.getMappedRange().slice(0));
  staging.unmap();
  staging.destroy();

  const partStaging = device.createBuffer({
    size: count * 64,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const enc = device.createCommandEncoder();
  enc.copyBufferToBuffer(sim.particlesBuffer, handle.particleBase * 64, partStaging, 0, count * 64);
  device.queue.submit([enc.finish()]);
  await partStaging.mapAsync(GPUMapMode.READ);
  const partF32 = new Float32Array(partStaging.getMappedRange().slice(0));
  partStaging.unmap();
  partStaging.destroy();

  const seenSlots = new Set<number>();
  let prevDistSq = Number.POSITIVE_INFINITY;
  for (let i = 0; i < count; i++) {
    const key = entries[i * 4 + 0] as number;
    const slot = entries[i * 4 + 1] as number;
    const em = entries[i * 4 + 2] as number;
    expect(key).not.toBe(0xffffffff);
    expect(em).toBe(handle.emitterSlot);
    expect(seenSlots.has(slot)).toBe(false);
    seenSlots.add(slot);

    const local = slot - handle.particleBase;
    const dx = (partF32[local * 16 + 0] as number) - camPos[0];
    const dy = (partF32[local * 16 + 1] as number) - camPos[1];
    const dz = (partF32[local * 16 + 2] as number) - camPos[2];
    const distSq = dx * dx + dy * dy + dz * dz;
    expect(distSq).toBeLessThanOrEqual(prevDistSq + 1e-4);
    prevDistSq = distSq;
  }
  expect(seenSlots.size).toBe(count);

  sorter.destroy();
  sim.destroy();
  device.destroy();
});

test("byAge sorts older particles behind younger particles even when closer to camera", async () => {
  const h = await createSortHarness();
  const emOld = makeBillboardEmitter({
    name: "age",
    color: [1, 0, 0, 1],
    blend: "alpha",
    sortMode: "byAge",
  });
  const emYoung = makeBillboardEmitter({
    name: "age",
    color: [0, 0, 1, 0.5],
    blend: "alpha",
    sortMode: "byAge",
  });
  const handle = h.sim.allocate(16);
  h.pr.setDraws([{ handle, renderMode: "billboard", blendMode: "alpha", sortMode: "byAge" }]);

  h.sim.setEmitter(handle, {
    emitter: emOld,
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 1],
    seed: 1,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 0,
    dt: 0,
    elapsed: 0,
  });
  await h.renderFrame();
  await h.ready();

  // Step 1: spawn older red particle NEARER to camera (z=+1).
  h.sim.setEmitter(handle, {
    emitter: emOld,
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 1],
    seed: 1,
    spawnCount: 1,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.2,
    elapsed: 0.2,
  });
  await h.renderFrame();

  // Step 2: spawn younger translucent blue particle FARTHER from camera (z=-1).
  // In byAge mode, older red draws first and younger blue blends over it!
  h.sim.setEmitter(handle, {
    emitter: emYoung,
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -1],
    seed: 1,
    spawnCount: 1,
    spawnSeqBase: 1,
    stepCount: 2,
    dt: 0.05,
    elapsed: 0.25,
  });
  await h.renderFrame();

  const px = await readCenterRgba(h.device, h.target);
  // Blue (0.5) over red (1.0) => purple with both R and B clearly present.
  expect(px[0]).toBeGreaterThan(80);
  expect(px[2]).toBeGreaterThan(80);
  expect(Math.abs(px[0] - px[2])).toBeLessThan(15);

  h.destroy();
});

test("sortMode none and ribbon emitters add zero sort compute passes", async () => {
  const h = await createSortHarness();
  const emUnsorted = makeBillboardEmitter({
    name: "unsorted",
    color: [1, 0, 0, 1],
    blend: "alpha",
    sortMode: "none",
  });
  const emRibbon = makeBillboardEmitter({
    name: "rib",
    color: [0, 1, 0, 1],
    blend: "alpha",
    sortMode: "byDistance",
    mode: "ribbon",
  });
  const h1 = h.sim.allocate(16);
  const h2 = h.sim.allocate(16);
  h.pr.setDraws([
    { handle: h1, renderMode: "billboard", blendMode: "alpha", sortMode: "none" },
    { handle: h2, renderMode: "ribbon", blendMode: "alpha", sortMode: "byDistance" },
  ]);

  h.sim.setEmitter(h1, {
    emitter: emUnsorted,
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    seed: 1,
    spawnCount: 1,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.016,
    elapsed: 0.016,
  });
  h.sim.setEmitter(h2, {
    emitter: emRibbon,
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    seed: 2,
    spawnCount: 2,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 0.016,
    elapsed: 0.016,
  });
  await h.renderFrame();
  await h.ready();
  const snap = await h.renderFrame();

  expect(snap.passes.some((p) => p.id.includes("particles.sort"))).toBe(false);
  h.destroy();
});
