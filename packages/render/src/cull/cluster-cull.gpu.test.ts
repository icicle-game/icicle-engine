import { createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { type CameraView, projectionMatrix } from "../extract/camera.ts";
import { defaultLighting } from "../extract/scene-lighting.ts";
import { compositeFeature } from "../features/composite.ts";
import { createForwardPlus, forwardPlusPath } from "../forward-plus/forward-plus.ts";
import { pbrShadingModel, unlitShadingModel } from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { createHzbBuilder, hzbDimensions } from "./hzb.ts";

/** Builds a synthetic 2-level Cluster DAG mesh: 2 LOD-0 leaves (err 0, parentErr 0.2) + 1 LOD-1 root (err 0.2, parentErr -1). */
function syntheticDagMesh(): MeshData {
  // 2 quads side by side in Z = 0 plane, facing +Z.
  const positions = new Float32Array([
    ...[-1, -1, 0, 0, -1, 0, 0, 1, 0, -1, 1, 0],
    ...[0, -1, 0, 1, -1, 0, 1, 1, 0, 0, 1, 0],
  ]);
  const normals = new Float32Array(Array.from({ length: 8 }, () => [0, 0, 1, 1, 0, 0, 1]).flat());
  const attributes = new Uint32Array(8 * 3);
  for (let i = 0; i < 8; i++) attributes[i * 3 + 2] = 0xffffffff;

  // Cluster 0 (leaf left), Cluster 1 (leaf right), Cluster 2 (parent root spanning [-1, 1]).
  const clusters = new Uint32Array([...[0, 0, 4, 2], ...[4, 6, 4, 2], ...[8, 12, 4, 2]]);
  const clusterVertices = new Uint32Array([0, 1, 2, 3, 4, 5, 6, 7, 0, 5, 6, 3]);
  const clusterTriangles = new Uint8Array([
    ...[0, 1, 2, 0, 2, 3],
    ...[0, 1, 2, 0, 2, 3],
    ...[0, 1, 2, 0, 2, 3],
  ]);
  // Tight cull spheres + forward (+Z) normal cones with tight cutoff (0.1).
  const clusterBounds = new Float32Array([
    ...[-0.5, 0, 0, 1.2, 0, 0, 1, 0.1],
    ...[0.5, 0, 0, 1.2, 0, 0, 1, 0.1],
    ...[0, 0, 0, 1.5, 0, 0, 1, 0.1],
  ]);
  const clusterLod = new Uint32Array(3 * 12);
  const lodF = new Float32Array(clusterLod.buffer);
  // Leaf 0
  lodF.set([-0.5, 0, 0, 1.2, 0, 0, 0, 1.8, 0, 0.25], 0);
  clusterLod[10] = 0 | 0x100;
  // Leaf 1
  lodF.set([0.5, 0, 0, 1.2, 0, 0, 0, 1.8, 0, 0.25], 12);
  clusterLod[22] = 0 | 0x100;
  // Parent root (LOD 1)
  lodF.set([0, 0, 0, 1.8, 0, 0, 0, 1.8, 0.25, -1], 24);
  clusterLod[34] = 1 | 0x200 | (1 << 16);

  return {
    bounds: new Float32Array([-1, -1, -0.01, 1, 1, 0.01]),
    sections: [{ firstCluster: 0, clusterCount: 3, leafClusterCount: 2 }],
    clusters,
    clusterBounds,
    clusterLod,
    clusterVertices,
    clusterTriangles,
    positions,
    normals,
    attributes,
  };
}

/** Single-cluster quad facing +Z with configurable cone cutoff. */
function singleQuadMesh(size = 1, coneCutoff = 0.05): MeshData {
  const s = size;
  const positions = new Float32Array([-s, -s, 0, s, -s, 0, s, s, 0, -s, s, 0]);
  const normals = new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat());
  const attributes = new Uint32Array(12);
  for (let i = 0; i < 4; i++) attributes[i * 3 + 2] = 0xffffffff;
  return {
    bounds: new Float32Array([-s, -s, -0.01, s, s, 0.01]),
    sections: [{ firstCluster: 0, clusterCount: 1, leafClusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 4, 2]),
    clusterBounds: new Float32Array([0, 0, 0, s * 1.5, 0, 0, 1, coneCutoff]),
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
    positions,
    normals,
    attributes,
  };
}

function makeCamera(target: GPUTexture, z: number, width: number, height: number): CameraView {
  return {
    id: "main",
    camera: 1,
    window: "main",
    order: 0,
    path: forwardPlusPath,
    target,
    viewport: [0, 0, width, height],
    clearColor: [0, 0, 0, 1],
    layers: 1,
    projection: projectionMatrix(
      {
        kind: "perspective",
        fovY: Math.PI / 3,
        near: 0.1,
        far: 500,
        scaling: "fixedHeight",
        pixelsPerUnit: 100,
        height: 10,
        matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
      },
      width,
      height,
    ),
    transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, z],
  };
}

async function readRgba(device: GPUDevice, texture: GPUTexture): Promise<Uint8Array> {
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
  const mapped = new Uint8Array(buf.getMappedRange());
  const out = new Uint8Array(texture.width * texture.height * 4);
  for (let y = 0; y < texture.height; y++) {
    out.set(
      mapped.subarray(y * bytesPerRow, y * bytesPerRow + texture.width * 4),
      y * texture.width * 4,
    );
  }
  buf.unmap();
  buf.destroy();
  return out;
}

test("HzbBuilder reduces a non-PoT Reversed-Z depth texture conservatively with min() down to 1x1", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const builder = createHzbBuilder(session);
  await builder.ready();

  // Render a known Reversed-Z depth pattern into a 6x6 depth32float (PoT HZB is 4x4, 3 mips).
  const srcW = 6;
  const srcH = 6;
  const dims = hzbDimensions(srcW, srcH);
  expect(dims).toEqual({ width: 4, height: 4, mipLevelCount: 3 });

  const depthTex = device.createTexture({
    size: [srcW, srcH],
    format: "depth32float",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.TEXTURE_BINDING,
  });
  const hzbTex = device.createTexture({
    size: [dims.width, dims.height],
    mipLevelCount: dims.mipLevelCount,
    format: "r32float",
    usage:
      GPUTextureUsage.STORAGE_BINDING | GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_SRC,
  });

  // Left half writes depth 0.25, right half writes depth 0.75.
  const shader = device.createShaderModule({
    code: /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let uv = vec2f(f32((v << 1u) & 2u), f32(v & 2u));
  return vec4f(uv * 2.0 - 1.0, 0.5, 1.0);
}
@fragment fn fs(@builtin(position) p: vec4f) -> @builtin(frag_depth) f32 {
  return select(0.75, 0.25, p.x < 3.0);
}
`,
  });
  const pipe = device.createRenderPipeline({
    layout: "auto",
    vertex: { module: shader },
    fragment: { module: shader, entryPoint: "fs", targets: [] },
    depthStencil: { format: "depth32float", depthWriteEnabled: true, depthCompare: "always" },
  });

  const enc = device.createCommandEncoder();
  const rp = enc.beginRenderPass({
    colorAttachments: [],
    depthStencilAttachment: {
      view: depthTex.createView(),
      depthLoadOp: "clear",
      depthStoreOp: "store",
      depthClearValue: 0,
    },
  });
  rp.setPipeline(pipe);
  rp.draw(3);
  rp.end();

  const cp = enc.beginComputePass();
  builder.encode(cp, depthTex, hzbTex);
  cp.end();

  const readMip = (mip: number, w: number, h: number) => {
    const bpr = 256;
    const buf = device.createBuffer({
      size: bpr * h,
      usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
    });
    enc.copyTextureToBuffer({ texture: hzbTex, mipLevel: mip }, { buffer: buf, bytesPerRow: bpr }, [
      w,
      h,
    ]);
    return { buf, w, h, bpr };
  };
  const m0 = readMip(0, 4, 4);
  const m1 = readMip(1, 2, 2);
  const m2 = readMip(2, 1, 1);

  device.queue.submit([enc.finish()]);
  const extract = async (m: { buf: GPUBuffer; w: number; h: number; bpr: number }) => {
    await m.buf.mapAsync(GPUMapMode.READ);
    const bytes = new Uint8Array(m.buf.getMappedRange());
    const out: number[] = [];
    for (let y = 0; y < m.h; y++) {
      const row = new Float32Array(bytes.buffer, bytes.byteOffset + y * m.bpr, m.w);
      out.push(...row);
    }
    m.buf.unmap();
    m.buf.destroy();
    return out;
  };

  const d0 = await extract(m0);
  const d1 = await extract(m1);
  const d2 = await extract(m2);
  // Mip 0 column 0 & 1 cover x=[0..3) -> 0.25; column 2 & 3 cover x=[3..6) -> 0.75.
  expect(d0.slice(0, 4)).toEqual([0.25, 0.25, 0.75, 0.75]);
  // Mip 1 left column is 0.25, right column is 0.75.
  expect(d1).toEqual([0.25, 0.75, 0.25, 0.75]);
  // Mip 2 (1x1 root) takes conservative min across entire screen = 0.25.
  expect(d2).toEqual([0.25]);
  device.destroy();
});

test("GPU Cluster DAG cut switches LOD with camera distance, culls back-facing cones safely, and rescues disoccluded clusters in Pass 2", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const width = 64;
  const height = 64;
  const target = device.createTexture({
    size: [width, height],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });

  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  const textures = new TextureTable();
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
    bindGroup: 1,
  });
  const models = [pbrShadingModel, unlitShadingModel];
  const viewList: CameraView[] = [makeCamera(target, 5, width, height)];
  const viewsObj = { views: viewList };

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
  const graph = createRenderGraph(session, {
    features: [
      ...fp.features,
      compositeFeature(session),
      { id: "icicle.motion_vectors", setup() {} },
      { id: "icicle.sky", setup() {} },
      { id: "icicle.upscale", setup() {} },
      { id: "icicle.view_mode", setup() {} },
      { id: "icicle.grid", setup() {} },
      { id: "icicle.highlight", setup() {} },
      { id: "icicle.debug_draw", setup() {} },
    ],
  });
  const redMat = fp.materials.add(
    readMaterial(
      { shadingModel: "icicle.unlit@1", params: { baseColorFactor: [1, 0, 0, 1] } },
      models,
    ),
  );
  const doubleSidedMat = fp.materials.add(
    readMaterial(
      {
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [0, 1, 0, 1] },
        renderState: { doubleSided: true },
      },
      models,
    ),
  );
  const blueMat = fp.materials.add(
    readMaterial(
      { shadingModel: "icicle.unlit@1", params: { baseColorFactor: [0, 0, 1, 1] } },
      models,
    ),
  );

  // 1. Test LOD switching with distance on synthetic 2-level DAG mesh.
  const dagMesh = geometry.add(syntheticDagMesh());
  const sDag = instances.allocate(1, 1);
  instances.write(sDag, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    bounds: dagMesh.bounds,
    firstCluster: dagMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: dagMesh.sections[0]?.clusterCount ?? 0,
    leafClusterCount: dagMesh.sections[0]?.leafClusterCount ?? 0,
    material: redMat,
    flags: 0,
    deformVertexBase: dagMesh.vertexBase,
    staticVertexBase: dagMesh.staticVertexBase,
    instanceData: 0,
  });
  await fp.ready();

  // Close camera (z = 4): parent error (0.25m) projects > 1px -> selects 2 LOD 0 leaves.
  viewList[0] = makeCamera(target, 4, width, height);
  graph.render([viewList[0]]);
  const closeStats = await fp.readClusterStats("main");
  expect(closeStats.lodDistribution[0]).toBe(2);
  expect(closeStats.lodDistribution[1]).toBe(0);

  // Far camera (z = 80): parent error projects < 1px -> collapses to 1 LOD 1 root!
  viewList[0] = makeCamera(target, 80, width, height);
  graph.render([viewList[0]]);
  const farStats = await fp.readClusterStats("main");
  expect(farStats.lodDistribution[0]).toBe(0);
  expect(farStats.lodDistribution[1]).toBe(1);

  // Deformed instance at far camera still emits only its 2 LOD 0 leaves!
  instances.write(sDag, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    bounds: dagMesh.bounds,
    firstCluster: dagMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: dagMesh.sections[0]?.clusterCount ?? 0,
    leafClusterCount: dagMesh.sections[0]?.leafClusterCount ?? 0,
    material: redMat,
    flags: 1, // instance_deformed
    deformVertexBase: dagMesh.vertexBase,
    staticVertexBase: dagMesh.staticVertexBase,
    instanceData: 0,
  });
  graph.render([viewList[0]]);
  const deformedStats = await fp.readClusterStats("main");
  expect(deformedStats.lodDistribution[0]).toBe(2);
  expect(deformedStats.lodDistribution[1]).toBe(0);
  instances.free(1);

  // 2. Test normal-cone backface culling with non-uniform scale, double-sided, and negative scale.
  const quadMesh = geometry.add(singleQuadMesh(1, 0.05));
  const sQuad = instances.allocate(2, 1);
  // Rotated 180 deg around Y (faces -Z, away from camera at +Z) with non-uniform scale (3, 1, 0.5).
  instances.write(sQuad, {
    world: [-3, 0, 0, 0, 0, 1, 0, 0, 0, 0, -0.5, 0],
    bounds: quadMesh.bounds,
    firstCluster: quadMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: redMat,
    flags: 0,
    deformVertexBase: quadMesh.vertexBase,
    staticVertexBase: quadMesh.staticVertexBase,
    instanceData: 0,
  });
  viewList[0] = makeCamera(target, 6, width, height);
  graph.render([viewList[0]]);
  const backCulled = await fp.readClusterStats("main");
  expect(backCulled.culledCone).toBe(1);
  expect(backCulled.visiblePass1 + backCulled.visiblePass2).toBe(0);

  // Same back-facing quad with double-sided material is NOT cone-culled.
  instances.write(sQuad, {
    world: [-3, 0, 0, 0, 0, 1, 0, 0, 0, 0, -0.5, 0],
    bounds: quadMesh.bounds,
    firstCluster: quadMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: doubleSidedMat,
    flags: 0,
    deformVertexBase: quadMesh.vertexBase,
    staticVertexBase: quadMesh.staticVertexBase,
    instanceData: 0,
  });
  graph.render([viewList[0]]);
  const dsStats = await fp.readClusterStats("main");
  expect(dsStats.culledCone).toBe(0);
  expect(dsStats.visiblePass1 + dsStats.visiblePass2).toBe(1);

  // Negative-determinant mirror (scale Z = -1, det < 0) skips cone cull cleanly.
  instances.write(sQuad, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0],
    bounds: quadMesh.bounds,
    firstCluster: quadMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: redMat,
    flags: 0,
    deformVertexBase: quadMesh.vertexBase,
    staticVertexBase: quadMesh.staticVertexBase,
    instanceData: 0,
  });
  graph.render([viewList[0]]);
  const mirrorStats = await fp.readClusterStats("main");
  expect(mirrorStats.culledCone).toBe(0);
  expect(mirrorStats.visiblePass1 + mirrorStats.visiblePass2).toBe(1);
  instances.free(2);

  // 3. Test Two-Pass Reversed-Z HZB occlusion culling + Pass 2 disocclusion rescue.
  const wallMesh = geometry.add(singleQuadMesh(4, 1.0));
  const hiddenMesh = geometry.add(singleQuadMesh(0.4, 1.0));
  const sWall = instances.allocate(3, 1);
  const sHidden = instances.allocate(4, 1);
  instances.write(sWall, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 2],
    bounds: wallMesh.bounds,
    firstCluster: wallMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: redMat,
    flags: 0,
    deformVertexBase: wallMesh.vertexBase,
    staticVertexBase: wallMesh.staticVertexBase,
    instanceData: 0,
  });
  instances.write(sHidden, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -4],
    bounds: hiddenMesh.bounds,
    firstCluster: hiddenMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: blueMat,
    flags: 0,
    deformVertexBase: hiddenMesh.vertexBase,
    staticVertexBase: hiddenMesh.staticVertexBase,
    instanceData: 0,
  });

  // Frame A: populate HZB with the wall at z=2.
  instances.advancePrevWorlds();
  viewList[0] = makeCamera(target, 6, width, height);
  graph.render([viewList[0]]);
  // Frame B (stationary): hidden blue quad at z=-4 is occluded by wall's HZB!
  instances.advancePrevWorlds();
  graph.render([viewList[0]]);
  const occStats = await fp.readClusterStats("main");
  expect(occStats.culledHzb).toBe(1);
  expect(occStats.visiblePass1).toBe(1);
  expect(occStats.visiblePass2).toBe(0);

  // Frame C: wall moves far away (x = 100); Pass 1 thinks blue quad is occluded by Frame B's HZB,
  // then mid-frame HZB has no wall, so Pass 2 rescues the blue quad immediately on Frame C!
  instances.writeWorld(sWall, 1, [1, 0, 0, 100, 0, 1, 0, 0, 0, 0, 1, 2]);
  instances.advancePrevWorlds();
  graph.render([viewList[0]]);
  const rescueStats = await fp.readClusterStats("main");
  expect(rescueStats.visiblePass2).toBe(1);

  // Verify center pixel is actually blue (rescued quad rendered on the very same frame!).
  const pixels = await readRgba(device, target);
  const center = (Math.floor(height / 2) * width + Math.floor(width / 2)) * 4;
  expect(pixels[center + 2]).toBeGreaterThan(200);

  // 4. Test residency-aware streamed cut clamping + GPU page feedback (USED bit and priority).
  instances.free(3);
  instances.free(4);
  const streamedLod = new Uint32Array(36);
  const sf32 = new Float32Array(streamedLod.buffer);
  // Cluster 0: LOD 1 root in Page 0, childPage = 1, lodError = 0.08.
  sf32.set([0, 0, 0, 1.5, 0, 0, 0, 1.5, 0.08, -1], 0);
  streamedLod[10] = 1 | 0x200; // level 1, isRoot
  streamedLod[11] = 0 | (1 << 16); // localPage = 0, childPage = 1
  // Clusters 1 & 2: LOD 0 leaves in Page 1, childPage = 0xffff, parentError = 0.08.
  for (let i = 0; i < 2; i++) {
    const o = (i + 1) * 12;
    sf32.set([0, 0, 0, 1.5, 0, 0, 0, 1.5, 0, 0.08], o);
    streamedLod[o + 10] = 0 | 0x100; // level 0, isLeaf
    streamedLod[o + 11] = 1 | (0xffff << 16); // localPage = 1, childPage = none
  }
  const streamedMesh = geometry.add({
    bounds: [-1, -1, 0, 1, 1, 0],
    sections: [{ firstCluster: 0, clusterCount: 3, leafClusterCount: 2 }],
    clusters: new Uint32Array([0, 0, 4, 2, 0, 0, 4, 2, 0, 0, 4, 2]),
    clusterBounds: new Float32Array([
      0, 0, 0, 1.5, 0, 0, 1, 1, 0, 0, 0, 1.5, 0, 0, 1, 1, 0, 0, 0, 1.5, 0, 0, 1, 1,
    ]),
    clusterLod: streamedLod,
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
    positions: new Float32Array([-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0]),
    normals: new Float32Array(28).fill(0).map((_, i) => (i % 7 === 2 ? 1 : 0)),
    attributes: new Uint32Array(12).fill(0xffffffff),
    streaming: {
      pages: [
        { section: 0, clusterOffset: 0, clusterCount: 1, vertexCount: 4, deps: [], chunkId: "" },
        {
          section: 0,
          clusterOffset: 1,
          clusterCount: 2,
          vertexCount: 4,
          deps: [0],
          chunkId: "mesh/streamed/page-1.bin",
        },
      ],
    },
  });
  const sStream = instances.allocate(5, 1);
  instances.write(sStream, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    bounds: streamedMesh.bounds,
    firstCluster: streamedMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 3,
    leafClusterCount: 2,
    material: redMat,
    flags: 0,
    deformVertexBase: streamedMesh.vertexBase,
    staticVertexBase: streamedMesh.staticVertexBase,
    instanceData: 0,
    pageBase: streamedMesh.pageBase,
  });

  // Close camera with only Page 0 resident: clamps cut to LOD 1 root (zero holes) and requests Page 1.
  viewList[0] = makeCamera(target, 3, width, height);
  instances.advancePrevWorlds();
  graph.render([viewList[0]]);
  const clampedStats = await fp.readClusterStats("main");
  const fbClamped = await fp.readPageFeedback("main");
  const pb = streamedMesh.pageBase ?? 0;
  expect(clampedStats.lodDistribution[1]).toBe(1);
  expect(clampedStats.lodDistribution[0]).toBe(0);
  expect(((fbClamped[pb] ?? 0) & 0x80000000) !== 0).toBe(true);
  expect((fbClamped[pb + 1] ?? 0) & 0x7fffffff).toBeGreaterThan(0);

  // Mount Page 1: cut descends seamlessly to both LOD 0 leaves, marking Page 1 USED and Page 0 unused.
  const page1Alloc = geometry.mountPage(streamedMesh, 1, {
    positions: new Float32Array([-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0]),
    normals: new Float32Array(28).fill(0).map((_, i) => (i % 7 === 2 ? 1 : 0)),
    attributes: new Uint32Array(12).fill(0xffffffff),
    clusterVertices: new Uint32Array([0, 1, 2, 3, 0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3, 0, 1, 2, 0, 2, 3]),
    clusterOffsets: new Uint32Array([0, 0, 4, 2, 4, 6, 4, 2]),
  });
  instances.advancePrevWorlds();
  graph.render([viewList[0]]);
  const fineStats = await fp.readClusterStats("main");
  const fbFine = await fp.readPageFeedback("main");
  expect(fineStats.lodDistribution[0]).toBe(2);
  expect(fineStats.lodDistribution[1]).toBe(0);
  expect(fbFine[pb]).toBe(0);
  expect(((fbFine[pb + 1] ?? 0) & 0x80000000) !== 0).toBe(true);

  // Far camera: cut returns to Page 0, leaving Page 1 unused (evictable).
  viewList[0] = makeCamera(target, 60, width, height);
  instances.advancePrevWorlds();
  graph.render([viewList[0]]);
  const streamedFarStats = await fp.readClusterStats("main");
  const fbFar = await fp.readPageFeedback("main");
  expect(streamedFarStats.lodDistribution[1]).toBe(1);
  expect(streamedFarStats.lodDistribution[0]).toBe(0);
  expect(((fbFar[pb] ?? 0) & 0x80000000) !== 0).toBe(true);
  expect(fbFar[pb + 1]).toBe(0);

  // Unmount Page 1 and return close: clamps back to Page 0 with zero holes and requests Page 1 again.
  geometry.unmountPage(streamedMesh, 1);
  geometry.releasePage(page1Alloc);
  viewList[0] = makeCamera(target, 3, width, height);
  instances.advancePrevWorlds();
  graph.render([viewList[0]]);
  const fallbackStats = await fp.readClusterStats("main");
  const fbFallback = await fp.readPageFeedback("main");
  expect(fallbackStats.lodDistribution[1]).toBe(1);
  expect(fallbackStats.lodDistribution[0]).toBe(0);
  expect((fbFallback[pb + 1] ?? 0) & 0x7fffffff).toBeGreaterThan(0);
  expect(pixels[center]).toBeLessThan(50);
  device.destroy();
});
