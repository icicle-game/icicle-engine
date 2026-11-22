import { enumOf, f32, vec3f, vec4f } from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { readMaterial } from "./material.ts";
import { param, texture } from "./material-schema.ts";
import { MaterialTable, materialTableLibrary } from "./material-table.ts";
import { defineShadingModel } from "./shading-model.ts";

const library = { name: "acme", edition: "2026_pre", modules: {} };

const hair = defineShadingModel({
  id: "acme.hair",
  version: 1,
  shader: { library, module: "acme::hair" },
  schema: {
    shift: f32,
    baseColor: param(vec4f, { default: [1, 1, 1, 1] }),
    highlight: param(enumOf("single", "double"), { default: "single" }),
    baseColorTexture: texture,
  },
  functions: ["coverage"],
});

const unlit = defineShadingModel({
  id: "acme.unlit",
  version: 1,
  shader: { library, module: "acme::unlit" },
  schema: { color: vec3f },
  participates: (pass) => pass !== "icicle.prepass",
});

const outputs = 14;

const main = /* wgsl */ `
import icicle_material_table::{header, draw_bucket, no_draw_bucket};
import acme_hair_params;
import acme_unlit_params;

@group(0) @binding(0) var<storage, read> table: array<vec4u>;
@group(0) @binding(1) var<storage, read> textures: array<vec4u>;
@group(0) @binding(2) var<storage, read_write> out: array<f32>;

fn bucket(slot: u32, pass_index: u32) -> f32 {
  let b = draw_bucket(&table, slot, pass_index);
  return select(f32(b), -1.0, b == no_draw_bucket);
}

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let slot = id.x;
  let h = header(&table, slot);
  let o = slot * ${outputs}u;
  out[o] = h.alpha_cutoff;
  out[o + 13u] = select(0.0, 1.0, h.additive);
  out[o + 1u] = bucket(slot, 0u);
  out[o + 2u] = bucket(slot, 1u);
  if (slot == 3u) { return; }
  if (slot == 1u) {
    let p = acme_unlit_params::load(&table, h.params);
    out[o + 3u] = p.color.x; out[o + 4u] = p.color.y; out[o + 5u] = p.color.z;
    return;
  }
  let p = acme_hair_params::load(&table, h.params);
  let t = textures[2u * p.base_color_texture];
  out[o + 3u] = p.shift;
  out[o + 4u] = p.base_color.x; out[o + 5u] = p.base_color.y;
  out[o + 6u] = p.base_color.z; out[o + 7u] = p.base_color.w;
  out[o + 8u] = f32(p.highlight);
  out[o + 9u] = f32(p.base_color_texture);
  out[o + 10u] = f32(t.x); out[o + 11u] = f32(t.y); out[o + 12u] = f32(t.z);
}
`;

test("a compute shader decodes from the GPU Material Table exactly what the Materials hold", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const textures = new TextureTable();
  textures.place("icicle.texture:rocks.png", { group: 2, layer: 5, sampler: "nearest-clamp" });
  const materials = new MaterialTable({
    models: [hair, unlit],
    passes: [{ id: "icicle.prepass", positionOnly: true }, { id: "icicle.opaque" }],
    textures,
  });
  const read = (json: object) =>
    readMaterial({ shadingModel: "acme.hair@1", ...json }, [hair, unlit]);
  materials.add(
    read({
      params: {
        shift: 0.25,
        baseColor: [0.1, 0.2, 0.3, 1],
        highlight: "double",
        baseColorTexture: "icicle.texture:rocks.png",
      },
      renderState: { alphaMode: "mask", alphaCutoff: 0.3, additive: true },
    }),
  );
  materials.add(read({ shadingModel: "acme.unlit@1", params: { color: [4, 5, 6] } }));
  const changed = materials.add(read({ params: { shift: 7 } }));
  materials.set(changed, read({ params: { shift: -1 } }));
  materials.remove(materials.add(read({ params: { shift: 3 } })));

  const libraries = new ShaderLibraries();
  for (const model of [hair, unlit]) {
    libraries.register(model.params);
    libraries.register(model.shader.library);
  }
  libraries.register(materialTableLibrary);
  libraries.register({ name: "acme_test", edition: "2026_pre", modules: { "./main.wesl": main } });
  const cached = session.pipelines.compute("acme.decode", {
    shader: () => libraries.link({ root: "acme_test::main", tier: session.tier }),
    descriptor: { layout: "auto" },
  });
  await session.pipelines.ready();
  const pipeline = cached.pipeline;
  if (!pipeline) throw new Error(cached.diagnostics.map((d) => d.message).join("\n"));

  const size = 4 * outputs * 4;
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
      entries: [
        { binding: 0, resource: { buffer: materials.upload(session) } },
        { binding: 1, resource: { buffer: textures.upload(session) } },
        { binding: 2, resource: { buffer: out } },
      ],
    }),
  );
  pass.dispatchWorkgroups(4);
  pass.end();
  encoder.copyBufferToBuffer(out, 0, readback, 0, size);
  device.queue.submit([encoder.finish()]);
  await readback.mapAsync(GPUMapMode.READ);
  const decoded = Array.from(
    new Float32Array(readback.getMappedRange()),
    (v) => Math.round(v * 1e6) / 1e6,
  );
  device.destroy();

  // Per slot: alpha cutoff, prepass and opaque Draw Bucket, then the params, then whether it is additive.
  // Hair params end with the Texture Handle and its texture table entry: group, layer, sampler.
  // A removed Material's slot falls into no Draw Bucket.
  expect(decoded).toEqual([
    ...[0.3, 0, 1, 0.25, 0.1, 0.2, 0.3, 1, 1, 1, 2, 5, 3, 1],
    ...[0.5, -1, 2, 4, 5, 6, 0, 0, 0, 0, 0, 0, 0, 0],
    ...[0.5, 3, 4, -1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0],
    ...[0, -1, -1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
  ]);
  expect(materials.drawBuckets).toEqual([
    "icicle.prepass/acme.hair/mask",
    "icicle.opaque/acme.hair/mask",
    "icicle.opaque/acme.unlit/opaque",
    "icicle.prepass/icicle.positionOnly/opaque",
    "icicle.opaque/acme.hair/opaque",
  ]);
});
