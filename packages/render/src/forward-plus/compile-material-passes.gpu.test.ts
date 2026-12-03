import { type Fields, f32 } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { defineShadingModel } from "../materials/shading-model.ts";
import { compileMaterialPasses } from "../test/compile-material-passes.ts";
import { pbrShadingModel, unlitShadingModel } from "./shading-models.ts";

const acme = {
  name: "acme",
  edition: "2026_pre",
  modules: {
    "./flat.wesl": `
import acme_flat_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
@if(acme_flat_bright) const gain = 2.0;
@if(!acme_flat_bright) const gain = 1.0;
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(vec3f(p.level)); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return s.color * l.color * l.shadow; }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit * gain, 1.0); }
`,
    "./bound.wesl": `
import acme_bound_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
@group(3) @binding(0) var<uniform> extra: vec4f;
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(extra.rgb); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return s.color; }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit, 1.0); }
`,
  },
};

const flat = defineShadingModel({
  id: "acme.flat",
  version: 1,
  shader: { library: acme, module: "acme::flat" },
  schema: { level: f32 },
  switches: ["bright"],
});

test("every Shading Model compiles in every Material Pass, Render State and switch value, at every Capability Tier", async () => {
  const results = await compileMaterialPasses(navigator.gpu, [
    pbrShadingModel,
    unlitShadingModel,
    flat,
  ]);

  expect(results.filter((r) => r.status !== "ready")).toEqual([]);
  expect(new Set(results.map((r) => r.tier))).toEqual(new Set(["T0", "T1", "T2"]));
  const t0 = results.filter((r) => r.tier === "T0").map((r) => r.drawBucket);
  expect(t0).toEqual(
    expect.arrayContaining([
      "icicle.prepass/icicle.positionOnly/opaque",
      "icicle.prepass/icicle.positionOnly/opaque,doubleSided",
      "icicle.shadow/icicle.pbr/mask",
      "icicle.prepass/icicle.unlit/mask,doubleSided",
      "icicle.opaque/icicle.pbr/mask,doubleSided",
      "icicle.opaque/icicle.unlit/opaque",
      "icicle.opaque/acme.flat/opaque",
      "icicle.opaque/acme.flat+bright/opaque,doubleSided",
    ]),
  );
  // acme.flat has no coverage, so no mask Draw Bucket, and prepass and shadow share positionOnly.
  expect(t0.filter((key) => key.includes("acme.flat"))).toHaveLength(4);
}, 20_000);

test("a Shading Model that declares its own binding is rejected before anything compiles", async () => {
  const bound = defineShadingModel<Fields>({ ...flat, id: "acme.bound", switches: [], schema: {} });
  const withBinding = { ...bound, shader: { library: acme, module: "acme::bound" } };

  await expect(compileMaterialPasses(navigator.gpu, [withBinding])).rejects.toThrow(
    /acme\.bound declares a binding in acme::bound/,
  );
});
