import {
  type AssetStore,
  createApp,
  definePlugin,
  memoryAssetSource,
  Transform,
} from "@icicle-engine/core";
import { createGpuSession, type GpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { AssetResidency } from "../extract/asset-residency.ts";
import { ForwardPlusPlugin } from "../extract/forward-plus-plugin.ts";
import { MeshExtract, MeshRenderer } from "../extract/mesh-renderer.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import { type BakedMesh, type BakedMeshSdf, encodeBakedMesh } from "./baked-mesh.ts";
import { instancePoolLibrary } from "./instance-pool.ts";
import { MeshSdfPool, meshSdfLibrary } from "./mesh-sdf-pool.ts";

function packVoxel(dist: number, maxDist: number, u: number, v: number): number {
  const norm = Math.max(-1, Math.min(1, dist / maxDist));
  const s16 = Math.round(norm * 32767) & 0xffff;
  const u8 = Math.round(Math.max(0, Math.min(1, u)) * 255) & 0xff;
  const v8 = Math.round(Math.max(0, Math.min(1, v)) * 255) & 0xff;
  return (s16 | (u8 << 16) | (v8 << 24)) >>> 0;
}

/** Analytic unit-box BakedMeshSdf over [-0.75, 0.75]^3 at 8^3 resolution. */
function bakedCubeSdf(): BakedMeshSdf {
  const dims: [number, number, number] = [8, 8, 8];
  const min: [number, number, number] = [-0.75, -0.75, -0.75];
  const max: [number, number, number] = [0.75, 0.75, 0.75];
  const maxDist = Math.hypot(1.5, 1.5, 1.5);
  const voxels = new Uint32Array(8 * 8 * 8);
  for (let z = 0; z < 8; z++) {
    const pz = min[2] + ((z + 0.5) / 8) * 1.5;
    for (let y = 0; y < 8; y++) {
      const py = min[1] + ((y + 0.5) / 8) * 1.5;
      for (let x = 0; x < 8; x++) {
        const px = min[0] + ((x + 0.5) / 8) * 1.5;
        const qx = Math.abs(px) - 0.5;
        const qy = Math.abs(py) - 0.5;
        const qz = Math.abs(pz) - 0.5;
        const out = Math.hypot(Math.max(qx, 0), Math.max(qy, 0), Math.max(qz, 0));
        const inside = Math.min(Math.max(qx, Math.max(qy, qz)), 0);
        const dist = out + inside;
        voxels[(z * 8 + y) * 8 + x] = packVoxel(dist, maxDist, px + 0.5, py + 0.5);
      }
    }
  }
  return { min, max, dims, maxDist, flags: 0, voxels };
}

async function sampleOnGpu(
  session: GpuSession,
  pool: MeshSdfPool,
  queries: readonly (readonly [sdfId: number, x: number, y: number, z: number])[],
): Promise<[number, number, number][]> {
  const libs = new ShaderLibraries();
  libs.register(meshSdfLibrary);
  libs.register({
    name: "test_mesh_sdf",
    edition: "2026_pre",
    modules: {
      "./main.wesl": /* wgsl */ `
import icicle_mesh_sdf::sample_mesh_sdf;

@group(0) @binding(0) var<storage, read> sdf_pool: array<u32>;
@group(0) @binding(1) var<storage, read> queries: array<vec4f>;
@group(0) @binding(2) var<storage, read_write> results: array<vec4f>;

@compute @workgroup_size(1) fn main(@builtin(global_invocation_id) id: vec3u) {
  let q = queries[id.x];
  let sdf_id = bitcast<u32>(q.w);
  let r = sample_mesh_sdf(&sdf_pool, sdf_id, q.xyz);
  results[id.x] = vec4f(r, 0.0);
}
`,
    },
  });
  const linked = libs.link({
    root: "test_mesh_sdf::main",
    tier: session.tier,
    features: session.device.features,
  });
  const module = session.device.createShaderModule({ code: linked.code });
  const pipeline = await session.device.createComputePipelineAsync({
    layout: "auto",
    compute: { module, entryPoint: "main" },
  });

  const qBufData = new ArrayBuffer(queries.length * 16);
  const qF32 = new Float32Array(qBufData);
  const qU32 = new Uint32Array(qBufData);
  queries.forEach(([id, x, y, z], i) => {
    qF32[i * 4] = x;
    qF32[i * 4 + 1] = y;
    qF32[i * 4 + 2] = z;
    qU32[i * 4 + 3] = id;
  });
  const qBuf = session.createBuffer({
    label: "test.meshSdf.queries",
    size: qBufData.byteLength,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
  });
  session.device.queue.writeBuffer(qBuf, 0, qBufData);

  const outBuf = session.createBuffer({
    label: "test.meshSdf.out",
    size: queries.length * 16,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC,
  });
  const readBuf = session.createBuffer({
    label: "test.meshSdf.read",
    size: queries.length * 16,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const bg = session.device.createBindGroup({
    layout: pipeline.getBindGroupLayout(0),
    entries: [
      { binding: 0, resource: { buffer: pool.buffer } },
      { binding: 1, resource: { buffer: qBuf } },
      { binding: 2, resource: { buffer: outBuf } },
    ],
  });
  const enc = session.device.createCommandEncoder();
  const pass = enc.beginComputePass();
  pass.setPipeline(pipeline);
  pass.setBindGroup(0, bg);
  pass.dispatchWorkgroups(queries.length);
  pass.end();
  enc.copyBufferToBuffer(outBuf, 0, readBuf, 0, queries.length * 16);
  session.device.queue.submit([enc.finish()]);

  await readBuf.mapAsync(GPUMapMode.READ);
  const floats = new Float32Array(readBuf.getMappedRange().slice(0));
  readBuf.unmap();
  qBuf.destroy();
  outBuf.destroy();
  readBuf.destroy();

  return queries.map((_, i) => [
    floats[i * 4] as number,
    floats[i * 4 + 1] as number,
    floats[i * 4 + 2] as number,
  ]);
}

test("MeshSdfPool evaluates baked voxel SDFs and analytic sdBox fallbacks, and reuses freed ranges across dynamic growth", async () => {
  const session = await createGpuSession(navigator.gpu);
  try {
    const pool = new MeshSdfPool(session, { initialDescriptors: 2, initialVoxels: 512 });
    const baked = bakedCubeSdf();
    const idBaked = pool.add(baked, [-0.5, -0.5, -0.5, 0.5, 0.5, 0.5]);
    const idAnalytic = pool.add(null, [-1, -2, -1, 1, 2, 1]);
    expect(idBaked).toBeGreaterThan(0);
    expect(idAnalytic).toBeGreaterThan(0);

    // Trigger both descriptor growth and voxel growth while preserving existing data.
    const idExtra1 = pool.add(baked, [-0.5, -0.5, -0.5, 0.5, 0.5, 0.5]);
    const idExtra2 = pool.add(baked, [-0.5, -0.5, -0.5, 0.5, 0.5, 0.5]);
    expect(pool.stats().descriptors.used).toBe(4);
    expect(pool.stats().voxels.used).toBe(3 * 512);

    // Free and coalesce adjacent ranges, then reallocate without growing capacity.
    const capBefore = pool.stats().voxels.capacity;
    pool.release(idExtra1);
    pool.release(idExtra2);
    expect(pool.stats().voxels.used).toBe(512);
    const idReused = pool.add(baked, [-0.5, -0.5, -0.5, 0.5, 0.5, 0.5]);
    expect(pool.stats().voxels.capacity).toBe(capBefore);
    expect(idReused).toBeGreaterThan(0);

    const results = await sampleOnGpu(session, pool, [
      [idBaked, 0, 0, 0],
      [idBaked, 0, 0, 0.85],
      [idAnalytic, 0, 0, 0],
      [idAnalytic, 1.5, 0, 0],
      [idReused, 0, 0, 0],
    ]);
    const [r0, r1, r2, r3, r4] = results as [
      [number, number, number],
      [number, number, number],
      [number, number, number],
      [number, number, number],
      [number, number, number],
    ];
    expect(r0[0]).toBeLessThan(-0.35);
    expect(r1[0]).toBeCloseTo(0.35, 1);
    expect(Math.abs(r1[1] - 0.5)).toBeLessThan(0.12);
    expect(Math.abs(r1[2] - 0.5)).toBeLessThan(0.12);
    expect(r2[0]).toBeCloseTo(-1.0, 4);
    expect(r3[0]).toBeCloseTo(0.5, 4);
    expect(r4[0]).toBeCloseTo(r0[0], 4);
  } finally {
    session.device.destroy();
  }
});

test("a Mesh SDF past what the device allows a storage buffer is refused, its descriptor left for the next", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new MeshSdfPool(session, { initialDescriptors: 8, initialVoxels: 512 });
  const aabb = [-0.5, -0.5, -0.5, 0.5, 0.5, 0.5];
  const a = pool.add(null, aabb);
  pool.release(a);
  const before = pool.stats();
  const huge = { ...bakedCubeSdf(), voxels: { length: 2 ** 40 } as unknown as Uint32Array };
  expect(() => pool.add(huge, aabb)).toThrow(
    /^The Mesh SDF Pool needs \d+ bytes, more than the \d+ the device allows a storage buffer\.$/,
  );
  expect(pool.stats()).toEqual(before);
  expect(pool.add(null, aabb)).toBe(a);
  session.device.destroy();
});

test("AssetResidency populates MeshSdfPool and wires sdfId into InstancePool records", async () => {
  const baked: BakedMesh = {
    bounds: new Float32Array([-0.5, -0.5, -0.5, 0.5, 0.5, 0.5]),
    sections: [{ material: "icicle.material:mat.imaterial", firstCluster: 0, clusterCount: 1 }],
    sdfs: [bakedCubeSdf()],
    clusters: new Uint32Array([0, 0, 3, 1]),
    clusterBounds: new Float32Array([0, 0, 0, 1, 0, 0, 1, -1]),
    clusterVertices: new Uint32Array([0, 1, 2]),
    clusterTriangles: new Uint8Array([0, 1, 2]),
    positions: new Float32Array([-0.5, -0.5, 0, 0.5, -0.5, 0, 0, 0.5, 0]),
    normals: new Float32Array(21),
    attributes: new Uint32Array(9),
  };
  const files: Record<string, Uint8Array | string> = {
    "cube.mesh": encodeBakedMesh(baked),
    "mat.imaterial": JSON.stringify({ shadingModel: "icicle.pbr@2" }),
  };
  const filesPlugin = definePlugin({
    name: "test.files",
    register: [memoryAssetSource("test.files", files)],
  });
  const app = createApp({
    plugins: [ForwardPlusPlugin, filesPlugin],
    workers: 1,
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
    },
  });
  try {
    await app.start();
    const assets = app.assets as AssetStore;
    const meshHandle = assets.load("icicle.mesh:cube.mesh");
    const entity = app.world.spawn();
    app.world.insert(entity, Transform, {});
    app.world.insert(entity, MeshRenderer, { mesh: meshHandle, material: 0 });
    await app.assets.settled();
    app.step(0);
    app.step(0);

    const residency = app.world.resource(AssetResidency);
    expect(residency).toBeDefined();
    if (!residency?.meshSdf) return;
    const resident = residency.mesh(meshHandle);
    expect(resident?.sdfIds).toHaveLength(1);
    const sdfId = resident?.sdfIds?.[0] ?? 0;
    expect(sdfId).toBeGreaterThan(0);
    expect(residency.meshSdf.stats().voxels.used).toBe(512);

    const extract = app.world.resource(MeshExtract);
    expect(extract).toBeDefined();
    if (!extract) return;
    const slot = extract.instances.slotsOf(entity)?.first ?? 0;
    const instBuf = extract.instances.upload(extract.session);
    const libs = new ShaderLibraries();
    libs.register(instancePoolLibrary);
    libs.register({
      name: "test_inst_sdf",
      edition: "2026_pre",
      modules: {
        "./main.wesl": /* wgsl */ `
import icicle_instance_pool::Instance;
@group(0) @binding(0) var<storage, read> instances: array<Instance>;
@group(0) @binding(1) var<storage, read_write> out: array<u32>;
@compute @workgroup_size(1) fn main() { out[0] = instances[${slot}u].sdf_id; }
`,
      },
    });
    const linked = libs.link({
      root: "test_inst_sdf::main",
      tier: extract.session.tier,
      features: extract.session.device.features,
    });
    const pipe = await extract.session.device.createComputePipelineAsync({
      layout: "auto",
      compute: {
        module: extract.session.device.createShaderModule({ code: linked.code }),
        entryPoint: "main",
      },
    });
    const outBuf = extract.session.createBuffer({
      label: "test.instSdf.out",
      size: 4,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC,
    });
    const readBuf = extract.session.createBuffer({
      label: "test.instSdf.read",
      size: 4,
      usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
    });
    const enc = extract.session.device.createCommandEncoder();
    const pass = enc.beginComputePass();
    pass.setPipeline(pipe);
    pass.setBindGroup(
      0,
      extract.session.device.createBindGroup({
        layout: pipe.getBindGroupLayout(0),
        entries: [
          { binding: 0, resource: { buffer: instBuf } },
          { binding: 1, resource: { buffer: outBuf } },
        ],
      }),
    );
    pass.dispatchWorkgroups(1);
    pass.end();
    enc.copyBufferToBuffer(outBuf, 0, readBuf, 0, 4);
    extract.session.device.queue.submit([enc.finish()]);
    await readBuf.mapAsync(GPUMapMode.READ);
    const gpuSdfId = new Uint32Array(readBuf.getMappedRange())[0];
    readBuf.unmap();
    outBuf.destroy();
    readBuf.destroy();
    expect(gpuSdfId).toBe(sdfId);

    assets.release("icicle.mesh:cube.mesh");
    app.step(0);
    expect(residency.meshSdf.stats().descriptors.used).toBe(0);
    expect(residency.meshSdf.stats().voxels.used).toBe(0);
  } finally {
    await app.dispose();
  }
});
