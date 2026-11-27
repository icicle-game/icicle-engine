import type { GpuSession } from "@icicle-engine/gpu";
import { type InstanceRecord, instancePoolLibrary } from "../pools/instance-pool.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";

/**
 * Runs `main` (a compute entry point `main`) with `inputs` bound read-only at bindings 0..n-1 of
 * group 0 and `out: array<f32>` at binding n, over `workgroups` workgroups; returns `out`.
 */
export async function decode(
  session: GpuSession,
  libraries: readonly ShaderLibrary[],
  main: string,
  inputs: readonly GPUBuffer[],
  workgroups: number,
  outputs: number,
): Promise<number[]> {
  const { device } = session;
  const registry = new ShaderLibraries();
  for (const library of libraries) registry.register(library);
  registry.register({ name: "decode_test", edition: "2026_pre", modules: { "./main.wesl": main } });
  // The pipeline cache is keyed by name, and each call may bring a different shader.
  const cached = session.pipelines.compute(`decode_test/${main}`, {
    shader: () => registry.link({ root: "decode_test::main", tier: session.tier }),
    descriptor: { layout: "auto" },
  });
  await session.pipelines.ready();
  const pipeline = cached.pipeline;
  if (!pipeline) throw new Error(cached.diagnostics.map((d) => d.message).join("\n"));

  const size = 4 * outputs;
  const out = device.createBuffer({
    size,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC,
  });
  const readback = device.createBuffer({
    size,
    usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
  });
  const encoder = device.createCommandEncoder();
  const pass = encoder.beginComputePass();
  pass.setPipeline(pipeline);
  pass.setBindGroup(
    0,
    device.createBindGroup({
      layout: pipeline.getBindGroupLayout(0),
      entries: [...inputs, out].map((buffer, binding) => ({ binding, resource: { buffer } })),
    }),
  );
  pass.dispatchWorkgroups(workgroups);
  pass.end();
  encoder.copyBufferToBuffer(out, 0, readback, 0, size);
  device.queue.submit([encoder.finish()]);
  await readback.mapAsync(GPUMapMode.READ);
  return Array.from(new Float32Array(readback.getMappedRange()));
}

const fields = 25;
const decodeInstances = /* wgsl */ `
import icicle_instance_pool::Instance;

@group(0) @binding(0) var<storage, read> instances: array<Instance>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let i = instances[id.x];
  let o = id.x * ${fields}u;
  for (var r = 0u; r < 3u; r++) {
    for (var c = 0u; c < 4u; c++) { out[o + 4u * r + c] = i.world[r][c]; }
  }
  for (var k = 0u; k < 4u; k++) { out[o + 12u + k] = i.bounds[k]; }
  out[o + 16u] = f32(i.first_cluster);
  out[o + 17u] = f32(i.cluster_count);
  out[o + 18u] = f32(i.material);
  out[o + 19u] = f32(i.flags);
  out[o + 20u] = f32(i.deform_vertex_base);
  out[o + 21u] = f32(i.static_vertex_base);
  out[o + 22u] = f32(i.instance_data);
  out[o + 23u] = f32(i.leaf_cluster_count);
  out[o + 24u] = f32(i.sdf_id);
}
`;

/** The first `count` Instance Pool records as a shader reads them. */
export async function readInstances(
  session: GpuSession,
  buffer: GPUBuffer,
  count: number,
): Promise<InstanceRecord[]> {
  const out = await decode(
    session,
    [instancePoolLibrary],
    decodeInstances,
    [buffer],
    count,
    count * fields,
  );
  return Array.from({ length: count }, (_, i) => {
    const r = out.slice(i * fields, (i + 1) * fields);
    return {
      world: r.slice(0, 12),
      bounds: r.slice(12, 16),
      firstCluster: r[16] as number,
      clusterCount: r[17] as number,
      material: r[18] as number,
      flags: r[19] as number,
      deformVertexBase: r[20] as number,
      staticVertexBase: r[21] as number,
      instanceData: r[22] as number,
      leafClusterCount: r[23] as number,
      sdfId: r[24] as number,
    };
  });
}

/** The first `count` u32 words of a storage buffer, as a shader reads them. */
export async function readWords(
  session: GpuSession,
  buffer: GPUBuffer,
  count: number,
): Promise<number[]> {
  // Halves of 16 bits survive the trip through f32 exactly.
  const out = await decode(
    session,
    [],
    /* wgsl */ `
@group(0) @binding(0) var<storage, read> words: array<u32>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;
@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  out[2u * id.x] = f32(words[id.x] & 0xffffu);
  out[2u * id.x + 1u] = f32(words[id.x] >> 16u);
}
`,
    [buffer],
    count,
    2 * count,
  );
  return Array.from(
    { length: count },
    (_, i) => (out[2 * i] as number) + 65536 * (out[2 * i + 1] as number),
  );
}
