import { expect, test } from "vitest";
import { ShaderLibraries } from "./shader-libraries.ts";

const icicle = {
  name: "icicle",
  edition: "2026_pre",
  modules: {
    "./lighting.wesl": `
struct Light { direction: vec3f, color: vec3f }
fn shade(n: vec3f, l: Light) -> vec3f { return l.color * saturate(dot(n, l.direction)); }
`,
    "./texture.wesl": `
@if(icicle_tier_t2) fn page_scale() -> f32 { return 0.5; }
@elif(icicle_tier_t1) fn page_scale() -> f32 { return 0.25; }
@else fn page_scale() -> f32 { return 1.0; }
`,
  },
};

const acme = {
  name: "acme_toon",
  edition: "2026_pre",
  modules: {
    "./model.wesl": `
import icicle::lighting::Light;
fn shade(n: vec3f, l: Light) -> vec3f { return step(vec3f(0.5), l.color * dot(n, l.direction)); }
`,
    "./main.wesl": `
import icicle::lighting;
import icicle::lighting::Light;
import icicle::texture::page_scale;
import acme_toon::model;

@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
  let uv = vec2f(f32(i & 1u), f32(i >> 1u)) * page_scale();
  return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
}

@fragment fn fs() -> @location(0) vec4f {
  let l = Light(vec3f(0.0, 1.0, 0.0), vec3f(1.0));
  let n = vec3f(0.0, 1.0, 0.0);
  var lit = lighting::shade(n, l);
  @if(acme_toon_rim) lit += model::shade(n, l);
  return vec4f(lit, 1.0);
}
`,
  },
};

async function compile(code: string): Promise<readonly GPUCompilationMessage[]> {
  const adapter = await navigator.gpu.requestAdapter();
  const device = await adapter?.requestDevice();
  if (!device) throw new Error("no GPU device");
  try {
    // Keeps an invalid module's validation error out of the uncaptured-error log.
    device.pushErrorScope("validation");
    const module = device.createShaderModule({ code });
    await device.popErrorScope();
    return (await module.getCompilationInfo()).messages;
  } finally {
    device.destroy();
  }
}

test.each(["T0", "T1", "T2"] as const)(
  "the linked %s variant compiles on Dawn without diagnostics",
  async (tier) => {
    const libraries = new ShaderLibraries();
    libraries.register(icicle);
    libraries.register(acme);

    for (const acme_toon_rim of [false, true]) {
      const { code } = libraries.link({
        root: "acme_toon::main",
        tier,
        conditions: { acme_toon_rim },
      });
      expect(await compile(code)).toEqual([]);
    }
  },
);

test("a Dawn compile error locates the WESL line it came from", async () => {
  const libraries = new ShaderLibraries();
  libraries.register({
    name: "acme_toon",
    edition: "2026_pre",
    modules: {
      "./broken.wesl": "fn ok() -> f32 { return 1.0; }\nfn broken() -> f32 { return 1u; }\n",
    },
  });
  const linked = libraries.link({ root: "acme_toon::broken", tier: "T1" });

  const [error] = (await compile(linked.code)).filter((m) => m.type === "error");

  expect(error && linked.locate(error.offset)).toMatchObject({
    module: "acme_toon::broken",
    line: 2,
  });
});
