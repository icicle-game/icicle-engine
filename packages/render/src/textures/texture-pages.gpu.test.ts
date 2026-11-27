import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import { sampleAll } from "../test/sample-textures.ts";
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
    layout: device.createPipelineLayout({ bindGroupLayouts: [pages.layout] }),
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
  pass.setBindGroup(0, pages.bindGroup(table.upload(session), { sampleRenderTargets: false }));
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

test("a page group grows only as far as its Residency Budget holds, then throws instead of growing", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    groups: [{ format: "rgba8unorm", size: 4, layers: 1 }],
    renderTargets: { ...group, layers: 1 },
    bindGroup: 0,
  });
  // A 4×4 page with its 2×2 and 1×1 mip levels takes 84 bytes, so 300 holds 3 layers.
  pages.budgets = { "wrap/rgba8unorm/4": 300 };
  const white = baked("wrap", "nearest-clamp", [4, 4], () => [255, 255, 255, 255]);
  for (let i = 0; i < 3; i++) pages.add(white);
  expect(pages.groups[0]?.depthOrArrayLayers).toBe(3);
  expect(() => pages.add(white)).toThrow(
    "Texture Page Group wrap/rgba8unorm/4 needs 336 bytes, more than its Residency Budget of 300.",
  );
  expect(pages.groups[0]?.depthOrArrayLayers).toBe(3);
  session.device.destroy();
});

test("removing an atlas image records its region with its border as a hole of its page, which a full page reclaims by repacking its images before it grows", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    groups: [{ format: "rgba8unorm", size: 8, layers: 1, usage: "atlas" }],
    renderTargets: { ...group, layers: 1 },
    bindGroup: 0,
  });
  const image = () => baked("atlas", "nearest-clamp", [4, 2], () => [9, 9, 9, 255]);
  // Each takes 6×4 with its 1-pixel border: one shelf at the top of the page, one below it.
  const top = pages.add(image());
  const bottom = pages.add(image());
  expect(pages.holes(0)).toEqual([]);

  pages.remove(top);
  expect(pages.holes(0)).toEqual([{ layer: 0, x: 0, y: 0, width: 6, height: 4 }]);
  const repacks: Map<unknown, unknown>[] = [];
  pages.onRepack = (moves) => repacks.push(new Map(moves));
  // The page is full, so its images repack before it grows: the bottom one moves to the top.
  const next = pages.add(image());
  const moved = { ...bottom, rect: { ...bottom.rect, y: 1 / 8 } };
  expect(repacks).toEqual([new Map([[bottom, moved]])]);
  expect(next).toMatchObject({ layer: 0, rect: { x: 1 / 8, y: 5 / 8 } });
  expect(pages.holes(0)).toEqual([]);
  expect(pages.groups[0]?.depthOrArrayLayers).toBe(1);
  session.device.destroy();
});

test("TexturePages exposes a bind group layout and caches bind groups until table, sampleRenderTargets, or backing textures change", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    groups: [
      { format: "rgba8unorm", size: 4, layers: 1 },
      { format: "rgba8unorm", size: 8, layers: 1, usage: "atlas" },
    ],
    renderTargets: { format: "rgba8unorm", size: 4, layers: 1 },
    bindGroup: 0,
  });
  expect(pages.layout).toBeDefined();

  const tableA = new TextureTable();
  const tableB = new TextureTable();
  const bufA = tableA.upload(session);
  const bufB = tableB.upload(session);

  const initial = pages.bindGroup(bufA);
  expect(pages.bindGroup(bufA)).toBe(initial);

  const withoutRt = pages.bindGroup(bufA, { sampleRenderTargets: false });
  expect(withoutRt).not.toBe(initial);
  expect(pages.bindGroup(bufA, { sampleRenderTargets: false })).toBe(withoutRt);
  expect(pages.bindGroup(bufA)).toBe(initial);

  const otherTable = pages.bindGroup(bufB);
  expect(otherTable).not.toBe(initial);
  expect(pages.bindGroup(bufB)).toBe(otherTable);

  // First allocation in a group creates its backing texture (#reserve) and invalidates the cache.
  const wrapTex = () => baked("wrap", "nearest-clamp", [4, 4], () => [255, 255, 255, 255]);
  pages.add(wrapTex());
  const afterFirstReserve = pages.bindGroup(bufA);
  expect(afterFirstReserve).not.toBe(initial);
  expect(pages.bindGroup(bufA)).toBe(afterFirstReserve);

  // Growing the wrap group replaces its backing texture and invalidates the cache.
  pages.add(wrapTex());
  const afterGrow = pages.bindGroup(bufA);
  expect(afterGrow).not.toBe(afterFirstReserve);

  // Atlas first allocation invalidates, second shelf on the same page keeps the cached bind group.
  const atlasTex = () => baked("atlas", "nearest-clamp", [4, 2], () => [9, 9, 9, 255]);
  const top = pages.add(atlasTex());
  const afterAtlasReserve = pages.bindGroup(bufA);
  expect(afterAtlasReserve).not.toBe(afterGrow);

  pages.add(atlasTex());
  expect(pages.bindGroup(bufA)).toBe(afterAtlasReserve);

  // Removing and adding triggers an atlas #repack into a fresh texture, invalidating the cache.
  pages.remove(top);
  pages.add(atlasTex());
  const afterRepack = pages.bindGroup(bufA);
  expect(afterRepack).not.toBe(afterAtlasReserve);

  // placeImages within current size/layers reuses the render-target texture, keeping the cache.
  pages.placeImages([[4, 4]]);
  expect(pages.bindGroup(bufA)).toBe(afterRepack);

  // Growing render targets replaces the texture and invalidates the cache.
  pages.placeImages([[8, 8]]);
  const afterRenderTargetGrow = pages.bindGroup(bufA);
  expect(afterRenderTargetGrow).not.toBe(afterRepack);
  expect(pages.bindGroup(bufA)).toBe(afterRenderTargetGrow);

  session.device.destroy();
});
