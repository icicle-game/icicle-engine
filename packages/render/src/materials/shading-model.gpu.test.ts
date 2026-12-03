import { enumOf, type Fields, f32, i32, vec2f, vec3f, vec4u } from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import {
  defineShadingModel,
  materialTableLibrary,
  param,
  ShaderLibraries,
  texture,
} from "../index.ts";

const model = defineShadingModel({
  id: "acme.hair",
  version: 1,
  shader: { library: { name: "acme_hair", edition: "2026_pre", modules: {} }, module: "acme_hair" },
  schema: {
    shift: f32,
    baseColor: vec3f,
    tiling: vec2f,
    highlight: param(enumOf("single", "double"), { default: "single" }),
    baseColorTexture: texture,
    offset: i32,
    mask: vec4u,
  },
});

test("load decodes every param from the Material Table words at its laid-out offset", async () => {
  // The record starts one row into the table, behind a row of other data.
  const record = 1;
  const bytes = new ArrayBuffer(16 * record + model.layout.size);
  const word = (name: string): number => 4 * record + (model.layout.offsets[name] ?? -4) / 4;
  const floats = new Float32Array(bytes);
  const uints = new Uint32Array(bytes);
  floats.set([-0.25], word("shift"));
  floats.set([0.1, 0.2, 0.3], word("baseColor"));
  floats.set([2, 3], word("tiling"));
  uints.set([1], word("highlight"));
  uints.set([7], word("baseColorTexture"));
  new Int32Array(bytes).set([-5], word("offset"));
  uints.set([9, 10, 11, 12], word("mask"));

  const libraries = new ShaderLibraries();
  libraries.register(model.params);
  libraries.register(materialTableLibrary);
  libraries.register({
    name: "acme_main",
    edition: "2026_pre",
    modules: {
      "./main.wesl": `
import acme_hair_params::load;
@group(0) @binding(1) var<storage, read_write> out: array<f32, 14>;
@compute @workgroup_size(1) fn main() {
  let p = load(${record}u);
  out[0] = p.shift;
  out[1] = p.base_color.x; out[2] = p.base_color.y; out[3] = p.base_color.z;
  out[4] = p.tiling.x; out[5] = p.tiling.y;
  out[6] = f32(p.highlight);
  out[7] = f32(p.base_color_texture);
  out[8] = f32(p.offset);
  out[9] = f32(p.mask.x); out[10] = f32(p.mask.y); out[11] = f32(p.mask.z); out[12] = f32(p.mask.w);
}
`,
    },
  });
  const { code } = libraries.link({
    root: "acme_main::main",
    tier: "T1",
    constants: { materials_group: 0, materials_binding: 0 },
  });

  const adapter = await navigator.gpu.requestAdapter();
  const device = await adapter?.requestDevice();
  if (!device) throw new Error("no GPU device");
  const table = device.createBuffer({
    size: bytes.byteLength,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
  });
  const out = device.createBuffer({
    size: 14 * 4,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC,
  });
  const readback = device.createBuffer({
    size: 14 * 4,
    usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
  });
  device.queue.writeBuffer(table, 0, bytes);
  const pipeline = await device.createComputePipelineAsync({
    layout: "auto",
    compute: { module: device.createShaderModule({ code }) },
  });
  const encoder = device.createCommandEncoder();
  const pass = encoder.beginComputePass();
  pass.setPipeline(pipeline);
  pass.setBindGroup(
    0,
    device.createBindGroup({
      layout: pipeline.getBindGroupLayout(0),
      entries: [
        { binding: 0, resource: { buffer: table } },
        { binding: 1, resource: { buffer: out } },
      ],
    }),
  );
  pass.dispatchWorkgroups(1);
  pass.end();
  encoder.copyBufferToBuffer(out, 0, readback, 0, 14 * 4);
  device.queue.submit([encoder.finish()]);
  await readback.mapAsync(GPUMapMode.READ);
  const decoded = Array.from(new Float32Array(readback.getMappedRange()).slice(0, 13));
  device.destroy();

  expect(decoded.map((v) => Math.round(v * 1e6) / 1e6)).toEqual([
    -0.25, 0.1, 0.2, 0.3, 2, 3, 1, 7, -5, 9, 10, 11, 12,
  ]);
});

test("a Shading Model without params still gets a Params module that compiles", async () => {
  const bare = defineShadingModel<Fields>({ ...model, id: "acme.bare", schema: {} });
  const libraries = new ShaderLibraries();
  libraries.register(bare.params);
  libraries.register(materialTableLibrary);
  libraries.register({
    name: "acme_main",
    edition: "2026_pre",
    modules: {
      "./main.wesl": `
import acme_bare_params::load;
@compute @workgroup_size(1) fn main() { let p = load(0u); }
`,
    },
  });
  const { code } = libraries.link({
    root: "acme_main::main",
    tier: "T1",
    constants: { materials_group: 0, materials_binding: 0 },
  });

  const adapter = await navigator.gpu.requestAdapter();
  const device = await adapter?.requestDevice();
  if (!device) throw new Error("no GPU device");
  device.pushErrorScope("validation");
  const messages = (await device.createShaderModule({ code }).getCompilationInfo()).messages;
  await device.popErrorScope();
  device.destroy();

  expect(messages.map((m) => m.message)).toEqual([]);
});

// Shading functions also run in compute solves, so compiling them into a compute entry point
// rejects derivatives and discard.
test.each([
  ["a derivative", "return dpdx(p.shift);"],
  ["discard", "if (p.shift > 0.0) { discard; } return p.shift;"],
])(
  "a Shading Model using %s fails its compute pipeline with a diagnostic, at its WESL line when located",
  async (_, body) => {
    const session = await createGpuSession(navigator.gpu);
    const shading = {
      name: "acme",
      edition: "2026_pre",
      modules: {
        "./hair.wesl": `import acme_hair_params::Params;
fn surface(p: Params) -> f32 {
  ${body}
}
`,
        "./solve.wesl": `import acme_hair_params::load;
import acme::hair;
@compute @workgroup_size(1) fn main() { _ = hair::surface(load(0u)); }
`,
      },
    };
    const hair = defineShadingModel({
      ...model,
      shader: { library: shading, module: "acme::hair" },
    });
    const libraries = new ShaderLibraries();
    libraries.register(hair.params);
    libraries.register(materialTableLibrary);
    libraries.register(hair.shader.library);

    const solve = session.pipelines.compute("acme.solve", {
      shader: () =>
        libraries.link({
          root: "acme::solve",
          tier: session.tier,
          constants: { materials_group: 0, materials_binding: 0 },
        }),
      descriptor: { layout: "auto" },
    });
    await session.pipelines.ready();
    session.device.destroy();

    expect(solve.status).toBe("failed");
    expect(solve.diagnostics.length).toBeGreaterThan(0);
    expect(solve.diagnostics[0]?.message).toMatch(/forbidden|derivative|discard|compute/i);
    if (solve.diagnostics.some((d) => d.line !== undefined)) {
      expect(solve.diagnostics).toContainEqual(
        expect.objectContaining({ module: "acme::hair", line: 3 }),
      );
    } else {
      for (const d of solve.diagnostics) {
        expect(d.module).toBeUndefined();
        expect(d.column).toBeUndefined();
      }
    }
  },
);

test("a Shading Model with a WGSL compile error maps the diagnostic back to its WESL module and line", async () => {
  const session = await createGpuSession(navigator.gpu);
  const shading = {
    name: "acme",
    edition: "2026_pre",
    modules: {
      "./hair.wesl": `import acme_hair_params::Params;
fn surface(p: Params) -> f32 {
  let bad: f32 = p.base_color; return bad;
}
`,
      "./solve.wesl": `import acme_hair_params::load;
import acme::hair;
@compute @workgroup_size(1) fn main() { _ = hair::surface(load(0u)); }
`,
    },
  };
  const hair = defineShadingModel({
    ...model,
    shader: { library: shading, module: "acme::hair" },
  });
  const libraries = new ShaderLibraries();
  libraries.register(hair.params);
  libraries.register(materialTableLibrary);
  libraries.register(hair.shader.library);

  const solve = session.pipelines.compute("acme.solve.loc", {
    shader: () =>
      libraries.link({
        root: "acme::solve",
        tier: session.tier,
        constants: { materials_group: 0, materials_binding: 0 },
      }),
    descriptor: { layout: "auto" },
  });
  await session.pipelines.ready();
  session.device.destroy();

  expect(solve.status).toBe("failed");
  expect(solve.diagnostics).toContainEqual(
    expect.objectContaining({ module: "acme::hair", line: 3 }),
  );
});
