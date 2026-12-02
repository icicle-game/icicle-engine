import { expect, test } from "vitest";
import { ShaderLibraries } from "./shader-libraries.ts";

const icicle = {
  name: "icicle",
  edition: "2026_pre",
  modules: {
    "./lighting.wesl": `
struct Light { direction: vec3f }
fn irradiance(l: Light) -> f32 { return l.direction.y; }
`,
  },
};

const acme = {
  name: "acme_toon",
  edition: "2026_pre",
  modules: {
    "./main.wesl": `
import icicle::lighting::{Light, irradiance};
fn toon() -> f32 { return irradiance(Light(vec3f(0.0, 1.0, 0.0))); }
`,
  },
};

test("a library imports another library's declarations", () => {
  const libraries = new ShaderLibraries();
  libraries.register(icicle);
  libraries.register(acme);

  const { code } = libraries.link({ root: "acme_toon::main", tier: "T1" });

  expect(code).toContain("struct Light { direction: vec3f }");
  expect(code).toContain("fn irradiance(l: Light) -> f32");
  expect(code).toContain("return irradiance(Light(vec3f(0.0, 1.0, 0.0)));");
});

test("registering a second library under a taken name is rejected", () => {
  const libraries = new ShaderLibraries();
  libraries.register(icicle);

  expect(() => libraries.register({ ...icicle, modules: {} })).toThrow(
    /icicle.*already registered/,
  );
});

test("registering the same library again is a no-op, so Shading Models can share one", () => {
  const libraries = new ShaderLibraries();
  libraries.register(acme);
  libraries.register(icicle);

  libraries.register(icicle);

  expect(libraries.link({ root: "acme_toon::main", tier: "T1" }).code).toContain("fn toon()");
});

test("a library name must be an identifier usable as an import prefix", () => {
  const libraries = new ShaderLibraries();

  expect(() => libraries.register({ ...acme, name: "acme-toon" })).toThrow(/acme-toon/);
});

test("a position in the linked WGSL maps back to its WESL module, line and column", () => {
  const libraries = new ShaderLibraries();
  libraries.register(icicle);
  libraries.register(acme);

  const linked = libraries.link({ root: "acme_toon::main", tier: "T1" });

  expect(linked.locate(linked.code.indexOf("l.direction.y"))).toEqual({
    module: "icicle::lighting",
    line: 3,
    column: 41,
  });
  expect(linked.locate(linked.code.indexOf("vec3f(0.0, 1.0, 0.0)"))).toEqual({
    module: "acme_toon::main",
    line: 3,
    column: 44,
  });
});

test("same-named declarations from different libraries are renamed apart", () => {
  const libraries = new ShaderLibraries();
  libraries.register({
    name: "icicle",
    edition: "2026_pre",
    modules: { "./pbr.wesl": "fn shade() -> f32 { return 1.0; }\n" },
  });
  libraries.register({
    name: "acme_toon",
    edition: "2026_pre",
    modules: {
      "./model.wesl": "fn shade() -> f32 { return 2.0; }\n",
      "./main.wesl": `
import icicle::pbr;
import acme_toon::model;
fn both() -> f32 { return pbr::shade() + model::shade(); }
`,
    },
  });

  const { code } = libraries.link({ root: "acme_toon::main", tier: "T1" });
  const names = [...code.matchAll(/fn (\w+)\(\) -> f32 \{\s*return (\d\.0);/g)].map(
    ([, name, value]) => [name, value],
  );
  const [pbr, model] = [
    names.find(([, v]) => v === "1.0")?.[0],
    names.find(([, v]) => v === "2.0")?.[0],
  ];

  expect(pbr).not.toBe(model);
  expect(code).toContain(`return ${pbr}() + ${model}();`);
});

test("the Capability Tier picks the matching @if branch", () => {
  const libraries = new ShaderLibraries();
  libraries.register({
    name: "icicle",
    edition: "2026_pre",
    modules: {
      "./texture.wesl": `
@if(icicle_tier_t2) const path = 2u;
@elif(icicle_tier_t1) const path = 1u;
@else const path = 0u;
fn sample_path() -> u32 { return path; }
`,
    },
  });

  const paths = (["T0", "T1", "T2"] as const).map(
    (tier) =>
      libraries.link({ root: "icicle::texture", tier }).code.match(/const path = (\du)/)?.[1],
  );

  expect(paths).toEqual(["0u", "1u", "2u"]);
});

test("an Optional Feature turns on its condition, including the enable directive it guards", () => {
  const libraries = new ShaderLibraries();
  libraries.register({
    name: "icicle",
    edition: "2026_pre",
    modules: {
      "./main.wesl": "import icicle::half::one;\nfn main_one() -> f32 { return one(); }\n",
      "./half.wesl": `
@if(icicle_feature_shader_f16) enable f16;
@if(icicle_feature_shader_f16) fn one() -> f32 { return f32(1.0h); }
@else fn one() -> f32 { return 1.0; }
`,
    },
  });

  const withF16 = libraries.link({ root: "icicle::main", tier: "T1", features: ["shader-f16"] });
  const without = libraries.link({ root: "icicle::main", tier: "T1" });

  expect(withF16.code.trimStart()).toMatch(/^enable f16;/);
  expect(withF16.code).toContain("1.0h");
  expect(without.code).not.toContain("enable f16;");
  expect(without.code).not.toContain("1.0h");
});

test("namespaced conditions from passes, render states and switches pick branches", () => {
  const libraries = new ShaderLibraries();
  libraries.register({
    name: "acme_toon",
    edition: "2026_pre",
    modules: { "./rim.wesl": "@if(acme_toon_rim) const rim = 1u;\n@else const rim = 0u;\n" },
  });

  const on = libraries.link({
    root: "acme_toon::rim",
    tier: "T1",
    conditions: { acme_toon_rim: true },
  });
  const off = libraries.link({
    root: "acme_toon::rim",
    tier: "T1",
    conditions: { acme_toon_rim: false },
  });

  expect(on.code).toContain("const rim = 1u;");
  expect(off.code).toContain("const rim = 0u;");
});

test("a condition without a namespace, or one that claims the tier or a feature, is rejected", () => {
  const libraries = new ShaderLibraries();
  libraries.register(icicle);
  const link = (conditions: Record<string, boolean>) => () =>
    libraries.link({ root: "icicle::lighting", tier: "T1", conditions });

  expect(link({ rim: true })).toThrow(/rim.*namespace/);
  expect(link({ icicle_tier_t2: true })).toThrow(/icicle_tier_t2.*tier/);
  expect(link({ icicle_feature_subgroups: true })).toThrow(/icicle_feature_subgroups.*feature/);
});

test("a library declares a global at the group and binding its link constants give", () => {
  const libraries = new ShaderLibraries();
  libraries.register({
    name: "icicle",
    edition: "2026_pre",
    modules: {
      "./pool.wesl": `
@group(constants::pool_group) @binding(constants::pool_binding) var<storage, read> pool: array<u32>;
fn first() -> u32 { return pool[0]; }
`,
      "./main.wesl": `
import icicle::pool::first;
@compute @workgroup_size(1) fn main() { _ = first(); }
`,
    },
  });
  const link = (group: number, binding: number) =>
    libraries.link({
      root: "icicle::main",
      tier: "T1",
      constants: { pool_group: group, pool_binding: binding },
    }).code;

  expect(link(1, 3)).toContain("@group(1) @binding(3) var<storage, read> pool: array<u32>;");
  expect(link(0, 5)).toContain("@group(0) @binding(5) var<storage, read> pool: array<u32>;");
});
