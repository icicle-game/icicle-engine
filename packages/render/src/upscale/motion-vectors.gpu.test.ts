import { applyProjectionJitter, haltonJitterPx } from "@icicle-engine/core";
import {
  createGpuSession,
  createRenderGraph,
  type GpuSession,
  type GraphTexture,
  type RenderFeature,
} from "@icicle-engine/gpu";
import { describe, expect, test } from "vitest";
import { type CameraView, projectionMatrix } from "../extract/camera.ts";
import { defaultLighting } from "../extract/scene-lighting.ts";
import { compositeFeature } from "../features/composite.ts";
import { createForwardPlus, forwardPlusPath } from "../forward-plus/forward-plus.ts";
import { pbrShadingModel, unlitShadingModel } from "../forward-plus/shading-models.ts";
import { fromAffine, invert, multiply } from "../forward-plus/view-math.ts";
import { readMaterial } from "../materials/material.ts";
import { createParticleRenderer } from "../particles/render.ts";
import { createParticleSimulator } from "../particles/sim.ts";
import { readVfxEffect } from "../particles/vfx-asset.ts";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import {
  createVisibilityBuffer,
  visibilityBufferPath,
} from "../visibility-buffer/visibility-buffer.ts";
import { createMotionVectorsFeature } from "./motion-vectors.ts";

/** Decodes an IEEE-754 float16 bit pattern to JS number. */
function decodeF16(bits: number): number {
  const sign = (bits & 0x8000) !== 0 ? -1 : 1;
  const exp = (bits >> 10) & 0x1f;
  const mant = bits & 0x03ff;
  if (exp === 0) return sign * 2 ** -14 * (mant / 1024);
  if (exp === 31) return mant === 0 ? sign * Infinity : Number.NaN;
  return sign * 2 ** (exp - 15) * (1 + mant / 1024);
}

/** Single-cluster front-facing quad of half-size `s` on the z=0 plane. */
function quadMesh(s = 1.0): MeshData {
  const positions = new Float32Array([-s, -s, 0, s, -s, 0, s, s, 0, -s, s, 0]);
  const normals = new Float32Array([
    0, 0, 1, 1, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1,
  ]);
  const attributes = new Uint32Array(12);
  const uv = new Float32Array(attributes.buffer);
  const uvs = [0, 1, 1, 1, 1, 0, 0, 0];
  for (let i = 0; i < 4; i++) {
    uv[i * 3] = uvs[i * 2] as number;
    uv[i * 3 + 1] = uvs[i * 2 + 1] as number;
    attributes[i * 3 + 2] = 0xffffffff;
  }
  return {
    bounds: new Float32Array([-s, -s, -0.01, s, s, 0.01]),
    sections: [{ firstCluster: 0, clusterCount: 1, leafClusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 4, 2]),
    clusterBounds: new Float32Array([0, 0, 0, s * 1.5, 0, 0, 1, 0.1]),
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
    positions,
    normals,
    attributes,
  };
}

function perspectiveProj(width: number, height: number): number[] {
  return projectionMatrix(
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
    width,
    height,
  );
}

function projectToPixel(
  worldPos: readonly [number, number, number],
  transform: readonly number[],
  projection: readonly number[],
  width: number,
  height: number,
): [number, number] {
  const m = multiply(projection, invert(fromAffine(transform)));
  const [x, y, z] = worldPos;
  const cx = (m[0] as number) * x + (m[4] as number) * y + (m[8] as number) * z + (m[12] as number);
  const cy = (m[1] as number) * x + (m[5] as number) * y + (m[9] as number) * z + (m[13] as number);
  const cw =
    (m[3] as number) * x + (m[7] as number) * y + (m[11] as number) * z + (m[15] as number);
  const ndcX = cx / cw;
  const ndcY = cy / cw;
  return [(ndcX * 0.5 + 0.5) * width, (0.5 - ndcY * 0.5) * height];
}

async function readRg16fCenter(
  session: GpuSession,
  buffer: GPUBuffer,
  width: number,
  x: number,
  y: number,
): Promise<[number, number]> {
  const bytesPerRow = Math.ceil((width * 4) / 256) * 256;
  await session.device.queue.onSubmittedWorkDone();
  await buffer.mapAsync(GPUMapMode.READ);
  const data = new Uint16Array(buffer.getMappedRange());
  const rowU16 = bytesPerRow / 2;
  const idx = y * rowU16 + x * 2;
  const mv: [number, number] = [decodeF16(data[idx] as number), decodeF16(data[idx + 1] as number)];
  buffer.unmap();
  return mv;
}

async function readR8Pixel(
  session: GpuSession,
  buffer: GPUBuffer,
  width: number,
  x: number,
  y: number,
): Promise<number> {
  const bytesPerRow = Math.ceil(width / 256) * 256;
  await session.device.queue.onSubmittedWorkDone();
  await buffer.mapAsync(GPUMapMode.READ);
  const data = new Uint8Array(buffer.getMappedRange());
  const value = (data[y * bytesPerRow + x] as number) / 255;
  buffer.unmap();
  return value;
}

/** Copies `icicle.motionVectors` and `icicle.reactiveMask` into readback buffers each frame. */
function readbackFeature(
  mvBuffer: GPUBuffer,
  reactiveBuffer: GPUBuffer,
  width: number,
  height: number,
): RenderFeature {
  const mvBytesPerRow = Math.ceil((width * 4) / 256) * 256;
  const reactiveBytesPerRow = Math.ceil(width / 256) * 256;
  return {
    id: "test.readback_mv",
    after: ["icicle.motion_vectors", "icicle.particles.render"],
    before: ["icicle.tonemap"],
    setup(graph) {
      const mv = graph.published("icicle.motionVectors") as GraphTexture;
      const reactive = graph.published("icicle.reactiveMask") as GraphTexture;
      const mvOut = graph.importBuffer("test.mvOut", mvBuffer);
      const reactiveOut = graph.importBuffer("test.reactiveOut", reactiveBuffer);
      graph.copyPass(
        "readbackMv",
        {
          reads: [
            [mv, "copy-src"],
            [reactive, "copy-src"],
          ],
          writes: [
            [mvOut, "copy-dst"],
            [reactiveOut, "copy-dst"],
          ],
        },
        (enc, r) => {
          enc.copyTextureToBuffer(
            { texture: r.texture(mv) },
            { buffer: r.buffer(mvOut), bytesPerRow: mvBytesPerRow },
            [width, height],
          );
          enc.copyTextureToBuffer(
            { texture: r.texture(reactive) },
            { buffer: r.buffer(reactiveOut), bytesPerRow: reactiveBytesPerRow },
            [width, height],
          );
        },
      );
      graph.output(mvOut);
      graph.output(reactiveOut);
    },
  };
}

describe.each(["forwardPlus", "visibilityBuffer"] as const)(
  "motion vectors accuracy on %s",
  (pathKind) => {
    test("static scene with jitter yields zero MV, and camera/object motion stays under 0.25 px error", async () => {
      const session = await createGpuSession(navigator.gpu);
      const { device } = session;
      const width = 64;
      const height = 64;
      const models = [pbrShadingModel, unlitShadingModel];
      const pages = new TexturePages(session, {
        renderTargets: { format: "rgba8unorm-srgb", size: 1, layers: 1 },
        bindGroup: 1,
      });
      const textures = new TextureTable(pages.white);
      const geometry = new GeometryPool(session);
      const instances = new InstancePool();
      const viewsObj: { views: CameraView[] } = { views: [] };

      const target = session.createTexture({
        label: "mvTarget",
        size: [width, height],
        format: "rgba8unorm",
        usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
      });
      const mvBytesPerRow = Math.ceil((width * 4) / 256) * 256;
      const reactiveBytesPerRow = Math.ceil(width / 256) * 256;
      const mvReadback = session.createBuffer({
        label: "mvReadback",
        size: mvBytesPerRow * height,
        usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
      });
      const reactiveReadback = session.createBuffer({
        label: "reactiveReadback",
        size: reactiveBytesPerRow * height,
        usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
      });

      const renderer =
        pathKind === "forwardPlus"
          ? createForwardPlus({
              session,
              models,
              geometry,
              instances,
              textures,
              pages,
              views: viewsObj,
              frame: { lighting: defaultLighting, time: 0 },
            })
          : createVisibilityBuffer({
              session,
              models,
              geometry,
              instances,
              textures,
              pages,
              views: viewsObj,
              frame: { lighting: defaultLighting, time: 0 },
            });

      const basePath = pathKind === "forwardPlus" ? forwardPlusPath : visibilityBufferPath;
      const path = {
        ...basePath,
        features: [...basePath.features, "test.readback_mv"],
        options: { ...basePath.options, motionVectors: true },
      };

      const mat = renderer.materials.add(
        readMaterial(
          { shadingModel: "icicle.unlit@1", params: { baseColorFactor: [0.8, 0.4, 0.2, 1] } },
          models,
        ),
      );
      const mesh = geometry.add(quadMesh(1.4));
      const slot = instances.allocate(1, 1);
      const writeObjPos = (ox: number, oy: number) => {
        instances.write(slot, {
          world: [1, 0, 0, ox, 0, 1, 0, oy, 0, 0, 1, 0],
          bounds: mesh.bounds,
          firstCluster: mesh.sections[0]?.firstCluster ?? 0,
          clusterCount: 1,
          leafClusterCount: 1,
          material: mat,
          flags: 0,
          deformVertexBase: mesh.vertexBase,
          staticVertexBase: mesh.staticVertexBase,
          instanceData: 0,
        });
      };
      writeObjPos(0, 0);

      const graph = createRenderGraph(session, {
        features: [
          ...renderer.features,
          createMotionVectorsFeature(session, {}),
          readbackFeature(mvReadback, reactiveReadback, width, height),
          compositeFeature(session),
          { id: "icicle.sky", setup() {} },
          { id: "icicle.upscale", setup() {} },
          { id: "icicle.view_mode", setup() {} },
          { id: "icicle.grid", setup() {} },
          { id: "icicle.highlight", setup() {} },
          { id: "icicle.debug_draw", setup() {} },
        ],
      });

      const proj = perspectiveProj(width, height);
      const makeView = (
        camX: number,
        camY: number,
        prevCamX: number,
        prevCamY: number,
        frameIdx: number,
      ): CameraView => {
        const jitter = haltonJitterPx(frameIdx, 16);
        const jittered = Array.from(
          applyProjectionJitter(new Float32Array(proj), jitter, [width, height]),
        );
        return {
          id: "main",
          camera: 1,
          window: "main",
          order: 0,
          path,
          target,
          viewport: [0, 0, width, height],
          clearColor: [0, 0, 0, 1],
          layers: 1,
          projection: proj,
          transform: [1, 0, 0, camX, 0, 1, 0, camY, 0, 0, 1, 4],
          renderSize: [width, height],
          jitterPx: jitter,
          jitteredProjection: jittered,
          prevProjection: proj,
          prevTransform: [1, 0, 0, prevCamX, 0, 1, 0, prevCamY, 0, 0, 1, 4],
          resetHistory: false,
        };
      };

      // Warm up pipelines.
      instances.advancePrevWorlds();
      viewsObj.views = [makeView(0, 0, 0, 0, 0)];
      graph.render(viewsObj.views);
      await renderer.ready();
      await session.pipelines.ready();

      // 1. Static camera + static object under Halton jitter => MV must be (0, 0).
      instances.advancePrevWorlds();
      viewsObj.views = [makeView(0, 0, 0, 0, 3)];
      graph.render(viewsObj.views);
      const staticMv = await readRg16fCenter(session, mvReadback, width, 32, 32);
      expect(Math.abs(staticMv[0])).toBeLessThan(0.05);
      expect(Math.abs(staticMv[1])).toBeLessThan(0.05);

      // 2. Camera translates (+0.25, -0.15) while object stays still.
      instances.advancePrevWorlds();
      const prevCam = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 4];
      const currCam = [1, 0, 0, 0.25, 0, 1, 0, -0.15, 0, 0, 1, 4];
      viewsObj.views = [makeView(0.25, -0.15, 0, 0, 5)];
      graph.render(viewsObj.views);
      const camMv = await readRg16fCenter(session, mvReadback, width, 32, 32);
      // Center pixel (32.5, 32.5) unjittered corresponds to a point on z=0 plane at world (0.25, -0.15, 0).
      const currPx = projectToPixel([0.25, -0.15, 0], currCam, proj, width, height);
      const prevPx = projectToPixel([0.25, -0.15, 0], prevCam, proj, width, height);
      expect(Math.abs(camMv[0] - (prevPx[0] - currPx[0]))).toBeLessThan(0.25);
      expect(Math.abs(camMv[1] - (prevPx[1] - currPx[1]))).toBeLessThan(0.25);

      // 3. Camera stays still at origin, dynamic rigid body moves by (+0.3, +0.2).
      writeObjPos(0, 0);
      instances.advancePrevWorlds();
      viewsObj.views = [makeView(0, 0, 0, 0, 6)];
      graph.render(viewsObj.views);

      writeObjPos(0.3, 0.2);
      instances.advancePrevWorlds();
      viewsObj.views = [makeView(0, 0, 0, 0, 7)];
      graph.render(viewsObj.views);
      const objMv = await readRg16fCenter(session, mvReadback, width, 32, 32);
      // Point at camera center (0, 0, 0) on the moved quad had previous world pos (-0.3, -0.2, 0).
      const objCurrPx = projectToPixel([0, 0, 0], prevCam, proj, width, height);
      const objPrevPx = projectToPixel([-0.3, -0.2, 0], prevCam, proj, width, height);
      expect(Math.abs(objMv[0] - (objPrevPx[0] - objCurrPx[0]))).toBeLessThan(0.25);
      expect(Math.abs(objMv[1] - (objPrevPx[1] - objCurrPx[1]))).toBeLessThan(0.25);

      device.destroy();
    });
  },
);

test("reactiveMask marks icicle.image:* materials and blends 3D particles via max", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const width = 64;
  const height = 64;
  const models = [pbrShadingModel, unlitShadingModel];
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm-srgb", size: 1, layers: 1 },
    bindGroup: 1,
  });
  const textures = new TextureTable(pages.white);
  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  const viewsObj: { views: CameraView[] } = { views: [] };

  const target = session.createTexture({
    label: "reactiveTarget",
    size: [width, height],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const mvBytesPerRow = Math.ceil((width * 4) / 256) * 256;
  const reactiveBytesPerRow = Math.ceil(width / 256) * 256;
  const mvReadback = session.createBuffer({
    label: "mvReadbackReactive",
    size: mvBytesPerRow * height,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const reactiveReadback = session.createBuffer({
    label: "reactiveReadback",
    size: reactiveBytesPerRow * height,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });

  const fp = createForwardPlus({
    session,
    models,
    geometry,
    instances,
    textures,
    pages,
    views: viewsObj,
    frame: { lighting: defaultLighting, time: 0 },
  });
  const simulator = createParticleSimulator({ session });
  const particleRenderer = createParticleRenderer({
    session,
    simulator,
    pages,
    textures,
    geometry,
    views: {},
    frame: { lighting: defaultLighting },
  });

  // Left quad uses an offscreen icicle.image:0 material (auto reactive=1); right quad uses a regular material (reactive=0).
  const offscreenMat = fp.materials.add(
    readMaterial(
      {
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [1, 1, 1, 1], baseColorTexture: "icicle.image:0" },
      },
      models,
    ),
  );
  const normalMat = fp.materials.add(
    readMaterial(
      { shadingModel: "icicle.unlit@1", params: { baseColorFactor: [0.3, 0.5, 0.7, 1] } },
      models,
    ),
  );

  const mesh = geometry.add(quadMesh(0.7));
  const leftSlot = instances.allocate(1, 1);
  instances.write(leftSlot, {
    world: [1, 0, 0, -1.1, 0, 1, 0, 0, 0, 0, 1, 0],
    bounds: mesh.bounds,
    firstCluster: mesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: offscreenMat,
    flags: 0,
    deformVertexBase: mesh.vertexBase,
    staticVertexBase: mesh.staticVertexBase,
    instanceData: 0,
  });
  const rightSlot = instances.allocate(2, 1);
  instances.write(rightSlot, {
    world: [1, 0, 0, 1.1, 0, 1, 0, 0, 0, 0, 1, 0],
    bounds: mesh.bounds,
    firstCluster: mesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: normalMat,
    flags: 0,
    deformVertexBase: mesh.vertexBase,
    staticVertexBase: mesh.staticVertexBase,
    instanceData: 0,
  });

  // Spawn an opaque bright particle centered at world (0, 0, 0.5) in the middle of the frame.
  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "spark",
        capacity: 16,
        simulationSpace: "world",
        spawn: { rate: 0, bursts: [{ time: 0, count: 4 }] },
        init: {
          shape: { kind: "point" },
          lifetime: [2, 2],
          speed: [0, 0],
          size: [1.0, 1.0],
          color: [1, 0.9, 0.2, 1],
        },
        update: { gravity: [0, 0, 0], drag: 0 },
        render: { mode: "billboard", blend: "alpha", lit: false },
      },
    ],
  });
  const emHandle = simulator.allocate(16);
  const emSpec = effect.emitters[0];
  if (!emSpec) throw new Error("missing emitter");
  simulator.setEmitter(emHandle, {
    emitter: emSpec,
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0.5],
    seed: 1,
    spawnCount: 4,
    spawnSeqBase: 0,
    stepCount: 1,
    dt: 1 / 60,
    elapsed: 1 / 60,
    textureHandle: 0,
    drawVertexCount: 6,
    clusterCount: 1,
    reset: true,
  });
  particleRenderer.setDraws([{ handle: emHandle, renderMode: "billboard", blendMode: "alpha" }]);

  const path = {
    ...forwardPlusPath,
    features: [...forwardPlusPath.features, "icicle.particles.render", "test.readback_mv"],
    options: { ...forwardPlusPath.options, motionVectors: true },
  };
  const proj = perspectiveProj(width, height);
  viewsObj.views = [
    {
      id: "main",
      camera: 1,
      window: "main",
      order: 0,
      path,
      target,
      viewport: [0, 0, width, height],
      clearColor: [0, 0, 0, 1],
      layers: 1,
      projection: proj,
      transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 4],
      prevProjection: proj,
      prevTransform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 4],
    },
  ];

  const graph = createRenderGraph(session, {
    features: [
      simulator.feature,
      ...fp.features,
      createMotionVectorsFeature(session, {}),
      particleRenderer.renderFeature,
      readbackFeature(mvReadback, reactiveReadback, width, height),
      compositeFeature(session),
      { id: "icicle.sky", setup() {} },
      { id: "icicle.upscale", setup() {} },
      { id: "icicle.view_mode", setup() {} },
      { id: "icicle.grid", setup() {} },
      { id: "icicle.highlight", setup() {} },
      { id: "icicle.debug_draw", setup() {} },
    ],
  });

  // Warm up pipelines before spawning particles so simulator compute passes are ready.
  graph.render(viewsObj.views);
  await Promise.all([
    fp.ready(),
    simulator.ready(),
    particleRenderer.ready(),
    session.pipelines.ready(),
  ]);
  simulator.setEmitter(emHandle, {
    emitter: emSpec,
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0.5],
    seed: 1,
    spawnCount: 4,
    spawnSeqBase: 0,
    stepCount: 2,
    dt: 1 / 60,
    elapsed: 2 / 60,
    textureHandle: 0,
    drawVertexCount: 6,
    clusterCount: 1,
    reset: true,
  });
  graph.render(viewsObj.views);

  // Left quad (icicle.image:0 material) -> reactive == 1.0
  const leftReactive = await readR8Pixel(session, reactiveReadback, width, 15, 32);
  expect(leftReactive).toBeGreaterThan(0.95);

  // Center particle -> reactive > 0.5
  const particleReactive = await readR8Pixel(session, reactiveReadback, width, 32, 32);
  expect(particleReactive).toBeGreaterThan(0.5);

  // Right normal static quad -> reactive == 0
  const rightReactive = await readR8Pixel(session, reactiveReadback, width, 49, 32);
  expect(rightReactive).toBeLessThan(0.05);

  particleRenderer.destroy();
  simulator.destroy();
  device.destroy();
});
