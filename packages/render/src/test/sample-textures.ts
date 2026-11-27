import type { GpuSession } from "@icicle-engine/gpu";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import type { TexturePages } from "../textures/texture-pages.ts";
import type { TextureTable } from "../textures/texture-table.ts";

/**
 * Samples `[handle, u, v]` with zero gradients in a compute shader and reads the colors back as
 * bytes; `pagesAt` is the `@group` the pages bind at, 0 or 1.
 */
export async function sampleAll(
  session: GpuSession,
  pages: TexturePages,
  table: TextureTable,
  samples: readonly (readonly [number, number, number])[],
  pagesAt = 0,
): Promise<number[][]> {
  const libraries = new ShaderLibraries();
  libraries.register(pages.library);
  libraries.register({
    name: "acme_test",
    edition: "2026_pre",
    modules: {
      "./main.wesl": /* wgsl */ `
import icicle_texture::sample;

struct Sample { handle: u32, uv: vec2f }

@group(${1 - pagesAt}) @binding(0) var<storage, read> samples: array<Sample>;
@group(${1 - pagesAt}) @binding(1) var<storage, read_write> out: array<vec4f>;

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let s = samples[id.x];
  out[id.x] = sample(s.handle, s.uv, vec2f(0.0), vec2f(0.0));
}
`,
    },
  });
  const { device } = session;
  const ioLayout = device.createBindGroupLayout({
    entries: [
      { binding: 0, visibility: 4, buffer: { type: "read-only-storage" } },
      { binding: 1, visibility: 4, buffer: { type: "storage" } },
    ],
  });
  const bindGroupLayouts = pagesAt === 0 ? [pages.layout, ioLayout] : [ioLayout, pages.layout];
  const pipeline = await device.createComputePipelineAsync({
    layout: device.createPipelineLayout({ bindGroupLayouts }),
    compute: {
      module: device.createShaderModule({
        code: libraries.link({ root: "acme_test::main", tier: session.tier }).code,
      }),
    },
  });

  const input = new ArrayBuffer(16 * samples.length);
  samples.forEach(([handle, u, v], i) => {
    new Uint32Array(input, 16 * i, 1).set([handle]);
    new Float32Array(input, 16 * i + 8, 2).set([u, v]);
  });
  const inputBuffer = device.createBuffer({
    size: input.byteLength,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
  });
  device.queue.writeBuffer(inputBuffer, 0, input);
  const size = 16 * samples.length;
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
  pass.setBindGroup(pagesAt, pages.bindGroup(table.upload(session)));
  pass.setBindGroup(
    1 - pagesAt,
    device.createBindGroup({
      layout: ioLayout,
      entries: [
        { binding: 0, resource: { buffer: inputBuffer } },
        { binding: 1, resource: { buffer: out } },
      ],
    }),
  );
  pass.dispatchWorkgroups(samples.length);
  pass.end();
  encoder.copyBufferToBuffer(out, 0, readback, 0, size);
  device.queue.submit([encoder.finish()]);
  await readback.mapAsync(GPUMapMode.READ);
  const colors = Array.from(new Float32Array(readback.getMappedRange()), (c) =>
    Math.round(255 * c),
  );
  return samples.map((_, i) => colors.slice(4 * i, 4 * i + 4));
}
