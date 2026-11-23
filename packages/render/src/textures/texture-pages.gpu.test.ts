import { createGpuSession, type GpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import type { BakedTexture, TextureUsage } from "./baked-texture.ts";
import { TexturePages } from "./texture-pages.ts";
import { type SamplerKind, TextureTable } from "./texture-table.ts";

const group = { format: "rgba8unorm", size: 4, layers: 2 } as const;

/** Linear RGBA8 Baked Data of one level with the color of each pixel. */
function baked(
  usage: TextureUsage,
  sampler: SamplerKind,
  [width, height]: readonly [number, number],
  color: (x: number, y: number) => number[],
): BakedTexture {
  const data = new Uint8Array(4 * width * height);
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) data.set(color(x, y), 4 * (y * width + x));
  }
  return {
    colorSpace: "linear",
    usage,
    sampler,
    sourceSize: [width, height],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width,
    height,
    levels: [data],
  };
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
  const table = new TextureTable();
  table.place(
    "icicle.texture:whole.png",
    pages.add(baked("wrap", "linear-clamp", [4, 4], () => [10, 20, 30, 255])),
  );
  const gradient = pages.add(
    baked("wrap", "nearest-clamp", [4, 4], (x, y) => [60 * x, 60 * y, 200, 255]),
  );
  // Pixels 2..3 across and 1..2 down of the page.
  table.place("icicle.texture:frame.png", {
    ...gradient,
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
  const target = pages.groups[pages.renderTargetGroup];
  if (!target) throw new Error("missing render-target group");
  const table = new TextureTable();
  table.place(
    "icicle.texture:asset.png",
    pages.add(baked("wrap", "nearest-clamp", [4, 4], (x, y) => [60 * x, 60 * y, 200, 255])),
  );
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

test("full page groups grow by moving their pages, and every Texture Handle samples as it did before", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    groups: [
      { format: "rgba8unorm", size: 4, layers: 1 },
      { format: "rgba8unorm", size: 8, layers: 1, usage: "atlas" },
    ],
    renderTargets: { ...group, layers: 1 },
    bindGroup: 0,
  });
  const table = new TextureTable();
  const gradient = (x: number, y: number) => [60 * x, 60 * y, 7, 255];
  table.place("wrap/a", pages.add(baked("wrap", "nearest-clamp", [4, 4], gradient)));
  // A 4×2 nearest image takes 6×4 with its 1-pixel border, so the second opens a shelf below the first.
  table.place("atlas/a", pages.add(baked("atlas", "nearest-clamp", [4, 2], gradient)));
  table.place("atlas/b", pages.add(baked("atlas", "nearest-clamp", [4, 2], () => [9, 9, 9, 255])));
  const handles = ["wrap/a", "atlas/a", "atlas/b"].map((ref) => table.handleOf(ref));
  const probes = handles.flatMap((handle): [number, number, number][] => [
    [handle, 0.125, 0.375],
    [handle, 0.875, 0.625],
    // Outside its region, an atlas image samples its border: copies of its edge pixels.
    [handle, -0.1, 1.1],
  ]);
  const before = await sampleAll(session, pages, table, probes);

  // Both groups are full, so these move what is there into twice the layers.
  table.place("wrap/b", pages.add(baked("wrap", "nearest-clamp", [4, 4], () => [1, 2, 3, 255])));
  table.place("atlas/c", pages.add(baked("atlas", "nearest-clamp", [6, 6], () => [5, 5, 5, 255])));
  const after = await sampleAll(session, pages, table, [
    ...probes,
    [table.handleOf("wrap/b"), 0.5, 0.5],
    [table.handleOf("atlas/c"), 0.5, 0.5],
  ]);
  session.device.destroy();

  expect(before).toEqual([
    [0, 60, 7, 255],
    [180, 120, 7, 255],
    [0, 180, 7, 255], // clamped to the page's edge
    [0, 0, 7, 255],
    [180, 60, 7, 255],
    [0, 60, 7, 255],
    [9, 9, 9, 255],
    [9, 9, 9, 255],
    [9, 9, 9, 255],
  ]);
  expect(after).toEqual([...before, [1, 2, 3, 255], [5, 5, 5, 255]]);
  expect(handles).toEqual([1, 2, 3]);
});

test("a page group at the device's layer limit throws instead of growing", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    groups: [{ format: "rgba8unorm", size: 4, layers: 1 }],
    renderTargets: { ...group, layers: 1 },
    bindGroup: 0,
  });
  const white = baked("wrap", "nearest-clamp", [4, 4], () => [255, 255, 255, 255]);
  const max = session.device.limits.maxTextureArrayLayers;
  for (let i = 0; i < max; i++) pages.add(white);
  expect(() => pages.add(white)).toThrow(
    `Texture Page Group 0 is full: it has ${max} layers, the most the device allows.`,
  );
  session.device.destroy();
});

test("removing an atlas image records its region with its border as a hole of its page, which later images do not take yet", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    groups: [{ format: "rgba8unorm", size: 8, layers: 1, usage: "atlas" }],
    renderTargets: { ...group, layers: 1 },
    bindGroup: 0,
  });
  const image = () => baked("atlas", "nearest-clamp", [4, 2], () => [9, 9, 9, 255]);
  // Each takes 6×4 with its 1-pixel border: one shelf at the top of the page, one below it.
  const top = pages.add(image());
  pages.add(image());
  expect(pages.holes(0)).toEqual([]);

  pages.remove(top);
  expect(pages.holes(0)).toEqual([{ layer: 0, x: 0, y: 0, width: 6, height: 4 }]);
  // The page is full, so the next image opens a second layer rather than taking the hole.
  expect(pages.add(image()).layer).toBe(1);
  session.device.destroy();
});
