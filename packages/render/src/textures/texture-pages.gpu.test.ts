import { createGpuSession, type GpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import { TexturePages } from "./texture-pages.ts";
import { TextureTable } from "./texture-table.ts";

const group = { format: "rgba8unorm", size: 4, layers: 2 } as const;

/** Fills a layer of a page group with the color of each pixel. */
function fill(
  session: GpuSession,
  page: GPUTexture,
  layer: number,
  color: (x: number, y: number) => number[],
): void {
  const data = new Uint8Array(4 * page.width * page.height);
  for (let y = 0; y < page.height; y++) {
    for (let x = 0; x < page.width; x++) data.set(color(x, y), 4 * (y * page.width + x));
  }
  session.device.queue.writeTexture(
    { texture: page, origin: [0, 0, layer] },
    data,
    { bytesPerRow: 4 * page.width },
    [page.width, page.height],
  );
}

/** Samples `[handle, u, v]` with zero gradients in a compute shader and reads the colors back as bytes. */
async function sampleAll(
  session: GpuSession,
  pages: TexturePages,
  table: TextureTable,
  samples: readonly (readonly [number, number, number])[],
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

@group(1) @binding(0) var<storage, read> samples: array<Sample>;
@group(1) @binding(1) var<storage, read_write> out: array<vec4f>;

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let s = samples[id.x];
  out[id.x] = sample(s.handle, s.uv, vec2f(0.0), vec2f(0.0));
}
`,
    },
  });
  const { device } = session;
  const pipeline = await device.createComputePipelineAsync({
    layout: "auto",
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
  pass.setBindGroup(0, pages.bindGroup(pipeline.getBindGroupLayout(0), table.upload(session)));
  pass.setBindGroup(
    1,
    device.createBindGroup({
      layout: pipeline.getBindGroupLayout(1),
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

test("a Texture Handle with a UV rectangle samples only that region of its page", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    groups: [group],
    renderTargets: { ...group, layers: 1 },
    bindGroup: 0,
  });
  const [page] = pages.groups;
  if (!page) throw new Error("no asset page group");
  fill(session, page, 0, () => [10, 20, 30, 255]);
  fill(session, page, 1, (x, y) => [60 * x, 60 * y, 200, 255]);
  const table = new TextureTable();
  table.place("icicle.texture:whole.png", { group: 0, layer: 0, sampler: "linear-clamp" });
  // Pixels 2..3 across and 1..2 down of the second layer.
  table.place("icicle.texture:frame.png", {
    group: 0,
    layer: 1,
    sampler: "nearest-clamp",
    rect: { x: 0.5, y: 0.25, width: 0.5, height: 0.5 },
  });
  const whole = table.handleOf("icicle.texture:whole.png");
  const frame = table.handleOf("icicle.texture:frame.png");

  const colors = await sampleAll(session, pages, table, [
    [0, 0.5, 0.5],
    [whole, 0.5, 0.5],
    [frame, 0.25, 0.75],
    [frame, 0.75, 0.25],
  ]);
  session.device.destroy();

  expect(colors).toEqual([
    [255, 255, 255, 255], // handle 0 is no texture, which samples as white
    [10, 20, 30, 255],
    [120, 120, 200, 255], // pixel (2, 2)
    [180, 60, 200, 255], // pixel (3, 1)
  ]);
});

test("a pass renders into a render-target page while sampling asset pages, and a Texture Handle then samples what it rendered", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const pages = new TexturePages(session, {
    groups: [group],
    renderTargets: { ...group, layers: 1 },
    bindGroup: 0,
  });
  const [page, target] = [pages.groups[0], pages.groups[pages.renderTargetGroup]];
  if (!page || !target) throw new Error("missing page group");
  fill(session, page, 1, (x, y) => [60 * x, 60 * y, 200, 255]);
  const table = new TextureTable();
  table.place("icicle.texture:asset.png", { group: 0, layer: 1, sampler: "nearest-clamp" });
  table.place("icicle.view:minimap", {
    group: pages.renderTargetGroup,
    layer: 0,
    sampler: "nearest-clamp",
  });
  const asset = table.handleOf("icicle.texture:asset.png");

  // Copies the asset into the render-target page, pixel for pixel.
  const libraries = new ShaderLibraries();
  libraries.register(pages.library);
  libraries.register({
    name: "acme_copy",
    edition: "2026_pre",
    modules: {
      "./main.wesl": /* wgsl */ `
import icicle_texture::sample;
@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
  return vec4f(vec2f(f32(i & 1u), f32(i >> 1u)) * 4.0 - 1.0, 0.0, 1.0);
}
@fragment fn fs(@builtin(position) at: vec4f) -> @location(0) vec4f {
  return sample(${asset}u, at.xy / 4.0, vec2f(0.0), vec2f(0.0));
}
`,
    },
  });
  const module = device.createShaderModule({
    code: libraries.link({ root: "acme_copy::main", tier: session.tier }).code,
  });
  const pipeline = await device.createRenderPipelineAsync({
    layout: "auto",
    vertex: { module },
    fragment: { module, targets: [{ format: group.format }] },
  });
  device.pushErrorScope("validation");
  const encoder = device.createCommandEncoder();
  const pass = encoder.beginRenderPass({
    colorAttachments: [
      {
        view: target.createView({ dimension: "2d", baseArrayLayer: 0, arrayLayerCount: 1 }),
        loadOp: "clear",
        storeOp: "store",
      },
    ],
  });
  pass.setPipeline(pipeline);
  pass.setBindGroup(
    0,
    pages.bindGroup(pipeline.getBindGroupLayout(0), table.upload(session), {
      sampleRenderTargets: false,
    }),
  );
  pass.draw(3);
  pass.end();
  device.queue.submit([encoder.finish()]);
  const error = await device.popErrorScope();

  const colors = await sampleAll(session, pages, table, [
    [table.handleOf("icicle.view:minimap"), 0.625, 0.375],
  ]);
  device.destroy();

  expect(error?.message).toBeUndefined();
  expect(colors).toEqual([[120, 60, 200, 255]]); // pixel (2, 1)
});
