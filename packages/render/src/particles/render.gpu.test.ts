import type { Optional } from "@icicle-engine/core";
import { createGpuSession, createRenderGraph, type RenderPath } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { type CameraView, projectionMatrix } from "../extract/camera.ts";
import { defaultLighting } from "../extract/scene-lighting.ts";
import { compositeFeature } from "../features/composite.ts";
import { createForwardPlus, forwardPlusPath } from "../forward-plus/forward-plus.ts";
import { pbrShadingModel } from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { createParticleRenderer, type ParticleMeshBinding } from "./render.ts";
import { createParticleSimulator } from "./sim.ts";
import { readVfxEffect, type VfxEmitter } from "./vfx-asset.ts";

const identityWorld = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0] as const;

function makeQuadMesh(half = 0.5): MeshData {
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

async function renderSingleParticleMode(options: {
  tier?: Optional<"T0" | "T1">;
  emitter: VfxEmitter;
  /** A quad 8 m a side, scaled, facing +Z. */
  wall?: Optional<{ at: readonly [number, number, number]; scale?: Optional<number> }>;
  shadow?: Optional<{ shadowDistance: number; shadowMapSize: number }>;
  steps?: Optional<number>;
  meshData?: Optional<MeshData>;
  lighting?: Optional<{
    sunDirection: [number, number, number];
    sunColor: [number, number, number];
    sky: [number, number, number];
    ground: [number, number, number];
  }>;
}) {
  const session = await createGpuSession(navigator.gpu, {
    ...(options.tier ? { tier: options.tier } : {}),
  });
  const { device } = session;
  const size = 32;
  const target = session.createTexture({
    label: "particle test target",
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
  const view = makeCamera(target, path, 4);
  const views = { views: [view] };
  const frame = { lighting: options.lighting ?? defaultLighting, time: 0 };
  const fp = createForwardPlus({
    session,
    models: [pbrShadingModel],
    geometry,
    instances,
    textures,
    pages,
    views,
    frame,
    ...options.shadow,
  });

  if (options.wall) {
    const { at, scale: s = 1 } = options.wall;
    const wallMesh = geometry.add(makeQuadMesh(4));
    const matSlot = fp.materials.add(
      readMaterial(
        { shadingModel: "icicle.pbr@2", params: { baseColorFactor: [0.02, 0.02, 0.02, 1] } },
        [pbrShadingModel],
      ),
    );
    const slot = instances.allocate(1, 1);
    const sec = wallMesh.sections[0];
    if (!sec) throw new Error("missing wall section");
    instances.write(slot, {
      world: new Float32Array([s, 0, 0, at[0], 0, s, 0, at[1], 0, 0, s, at[2]]),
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

  let meshBinding: Optional<ParticleMeshBinding>;
  if (options.meshData) {
    const gm = geometry.add(options.meshData);
    const sec = gm.sections[0];
    if (!sec) throw new Error("missing mesh section");
    meshBinding = {
      vertexBase: gm.vertexBase,
      staticVertexBase: gm.staticVertexBase,
      firstCluster: sec.firstCluster,
      clusterCount: sec.clusterCount,
    };
  }

  const sim = createParticleSimulator({ session });
  const pr = createParticleRenderer({
    session,
    simulator: sim,
    pages,
    textures,
    geometry,
    views: {},
    frame,
  });
  const comp = compositeFeature(session);
  const graph = createRenderGraph(session, {
    features: [sim.feature, ...fp.features, pr.renderFeature, comp],
  });

  const handle = sim.allocate(options.emitter.capacity);
  pr.setDraws([
    {
      handle,
      renderMode: options.emitter.render.mode,
      blendMode: options.emitter.render.blend,
      ...(meshBinding ? { mesh: meshBinding } : {}),
    },
  ]);

  // First render triggers lazy pipeline requests; settle all pipelines then run simulation steps.
  sim.setEmitter(handle, {
    emitter: options.emitter,
    world: identityWorld,
    seed: 1,
    spawnCount: 0,
    spawnSeqBase: 0,
    stepCount: 0,
    dt: 0,
    elapsed: 0,
    drawVertexCount: options.emitter.render.mode === "mesh" ? 384 : 6,
    clusterCount: meshBinding?.clusterCount ?? 1,
  });
  graph.render([view]);
  await Promise.all([fp.ready(), sim.ready(), pr.ready(), session.pipelines.ready()]);

  const steps = options.steps ?? 1;
  for (let s = 1; s <= steps; s++) {
    const xPos =
      options.emitter.render.mode === "ribbon"
        ? -1.5 + (3.0 * (s - 1)) / Math.max(1, steps - 1)
        : 0;
    sim.setEmitter(handle, {
      emitter: options.emitter,
      world: [1, 0, 0, xPos, 0, 1, 0, 0, 0, 0, 1, 0],
      seed: 1,
      spawnCount: 1,
      spawnSeqBase: s - 1,
      stepCount: s,
      dt: 0.016,
      elapsed: s * 0.016,
      drawVertexCount: options.emitter.render.mode === "mesh" ? 384 : 6,
      clusterCount: meshBinding?.clusterCount ?? 1,
    });
    graph.render([view]);
  }
  await device.queue.onSubmittedWorkDone();
  const center = await readCenterRgba(device, target);

  pr.destroy();
  sim.destroy();
  target.destroy();
  device.destroy();
  return center;
}

test("renders billboard, stretchedBillboard, ribbon, and GeometryPool mesh particles across T0 and T1", async () => {
  // Billboard on T0 (validating T0 compatibility with no indirect-first-instance)
  const bb = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "bb",
        capacity: 16,
        init: { lifetime: [5, 5], speed: [0, 0], size: [2.5, 2.5], color: [1, 0.1, 0.1, 1] },
        render: { mode: "billboard", blend: "premultiplied" },
      },
    ],
  }).emitters[0] as VfxEmitter;
  const t0Px = await renderSingleParticleMode({ tier: "T0", emitter: bb });
  const t1Px = await renderSingleParticleMode({ tier: "T1", emitter: bb });
  expect(t0Px[0]).toBeGreaterThan(180);
  expect(t0Px[1]).toBeLessThan(80);
  expect(t0Px).toEqual(t1Px);

  // Stretched billboard along +Y velocity
  const stretched = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "st",
        capacity: 16,
        init: {
          lifetime: [5, 5],
          speed: [0, 0],
          velocityBias: [0, 10, 0],
          size: [1.5, 1.5],
          color: [0.1, 1, 0.1, 1],
        },
        render: { mode: "stretchedBillboard", blend: "additive", velocityStretch: 0.2 },
      },
    ],
  }).emitters[0] as VfxEmitter;
  const stPx = await renderSingleParticleMode({ emitter: stretched });
  expect(stPx[1]).toBeGreaterThan(180);

  // Ribbon connected strip sweeping across the screen center (x = -1.5 -> +1.5)
  const ribbon = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "rib",
        capacity: 16,
        init: { lifetime: [5, 5], speed: [0, 0], size: [1, 1], color: [0.1, 0.2, 1, 1] },
        render: {
          mode: "ribbon",
          blend: "alpha",
          ribbon: { width: 1.5, uvMode: "stretch", uvTileLength: 1, minVertexDistance: 0 },
        },
      },
    ],
  }).emitters[0] as VfxEmitter;
  const ribPx = await renderSingleParticleMode({ emitter: ribbon, steps: 5 });
  expect(ribPx[2]).toBeGreaterThan(180);

  // Mesh particle instanced from GeometryPool
  const meshEm = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "shard",
        capacity: 16,
        init: { lifetime: [5, 5], speed: [0, 0], size: [2.5, 2.5], color: [1, 1, 0.1, 1] },
        render: { mode: "mesh", mesh: "icicle.mesh:quad.mesh", blend: "premultiplied" },
      },
    ],
  }).emitters[0] as VfxEmitter;
  const meshPx = await renderSingleParticleMode({ emitter: meshEm, meshData: makeQuadMesh(0.8) });
  expect(meshPx[0]).toBeGreaterThan(180);
  expect(meshPx[1]).toBeGreaterThan(180);
});

test("zero-copy depthReadOnly soft particles fade smoothly near occluding geometry", async () => {
  const makeSoft = (softParticleFade: number) =>
    readVfxEffect({
      format: "icicle.vfx@1",
      emitters: [
        {
          name: "soft",
          capacity: 8,
          init: { lifetime: [5, 5], speed: [0, 0], size: [3, 3], color: [1, 1, 1, 1] },
          render: { mode: "billboard", blend: "alpha", softParticleFade },
        },
      ],
    }).emitters[0] as VfxEmitter;

  // Wall at z = -0.2 (0.2m behind particle at z = 0).
  const hardPx = await renderSingleParticleMode({
    emitter: makeSoft(0),
    wall: { at: [0, 0, -0.2] },
  });
  const softPx = await renderSingleParticleMode({
    emitter: makeSoft(2.0),
    wall: { at: [0, 0, -0.2] },
  });
  expect(hardPx[0]).toBeGreaterThan(180);
  expect(softPx[0]).toBeLessThan(hardPx[0] - 40);
  expect(softPx[0]).toBeGreaterThan(10);
});

const litEm = readVfxEffect({
  format: "icicle.vfx@1",
  emitters: [
    {
      name: "lit",
      capacity: 8,
      init: { lifetime: [5, 5], speed: [0, 0], size: [3, 3], color: [1, 1, 1, 1] },
      render: { mode: "billboard", blend: "premultiplied", lit: true },
    },
  ],
}).emitters[0] as VfxEmitter;

test("lit particles are shadowed by what their View's shadow cascade holds, whatever its reach and size", async () => {
  const shot = (scale: number) =>
    renderSingleParticleMode({
      emitter: litEm,
      // Between the particle and the sun, beside the line of sight.
      wall: { at: [1.5, 0, 1.5], scale },
      shadow: { shadowDistance: 8, shadowMapSize: 256 },
      lighting: {
        sunDirection: [1, 0, 1],
        sunColor: [3, 0, 0],
        sky: [0.1, 0.1, 0.1],
        ground: [0.1, 0.1, 0.1],
      },
    });
  const [shadowed] = await shot(0.15);
  const [sunlit] = await shot(0.001);
  expect(sunlit).toBeGreaterThan(200);
  expect(shadowed).toBeLessThan(120);
});

test("lit particles respond to sun and hemisphere/GI illumination", async () => {
  const brightPx = await renderSingleParticleMode({
    emitter: litEm,
    lighting: {
      sunDirection: [0, 0, 1],
      sunColor: [3, 0.2, 0.2],
      sky: [0.1, 0.1, 0.1],
      ground: [0.1, 0.1, 0.1],
    },
  });
  const dimPx = await renderSingleParticleMode({
    emitter: litEm,
    lighting: {
      sunDirection: [0, 0, 1],
      sunColor: [0, 0, 0],
      sky: [0.05, 0.05, 0.2],
      ground: [0.05, 0.05, 0.2],
    },
  });
  // Bright red sun illuminates red channel far higher than dim blue ambient.
  expect(brightPx[0]).toBeGreaterThan(dimPx[0] + 100);
  expect(dimPx[2]).toBeGreaterThan(dimPx[0]);
});
