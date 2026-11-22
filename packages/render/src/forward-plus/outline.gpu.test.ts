import { expect, test } from "vitest";
import { readMaterial } from "../materials/material.ts";
import { defineShadingModel, type ShadingModel } from "../materials/shading-model.ts";
import { forwardPlusScene, sphere } from "../test/forward-plus-scene.ts";
import { toonShadingModel } from "./shading-models.ts";

/** A sphere of radius 0.5 at the middle of the View. */
const small = [0.5, 0, 0, 0, 0, 0.5, 0, 0, 0, 0, 0.5, 0];

const toon = (params: object) =>
  readMaterial({ shadingModel: "icicle.toon@1", params }, [toonShadingModel]);

test("a toon Material with an outline width of 0 stays out of the outline Draw Bucket", async () => {
  const s = await forwardPlusScene(navigator.gpu, undefined, [toonShadingModel], 32);
  const outlinePass = async () => {
    await s.render();
    return s.graph.snapshot().passes.find((p) => p.id === "camera-1/outline");
  };
  s.add(
    sphere,
    s.forwardPlus.materials.add(toon({ outlineWidthMode: "screenCoordinates" })),
    small,
  );
  const unoutlined = await outlinePass();
  s.add(
    sphere,
    s.forwardPlus.materials.add(
      toon({ outlineWidthMode: "screenCoordinates", outlineWidthFactor: 0.05 }),
    ),
    small,
  );
  const outlined = await outlinePass();
  s.session.device.destroy();

  expect(unoutlined).toMatchObject({ culled: null, draws: 0 });
  expect(outlined).toMatchObject({
    draws: 1,
    drawBuckets: { "icicle.outline/icicle.toon/opaque": 1 },
  });
});

const acme = {
  name: "acme",
  edition: "2026_pre",
  modules: {
    "./plain.wesl": `
import acme_plain_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { unused: f32 }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(0.0); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(0.5, 0.5, 0.5, 1.0); }
`,
    "./inked.wesl": `
import acme_inked_params::Params;
import icicle::shading::{SurfaceInput, LightSample, VertexInput, OutlineExtent, outline_screen};
struct Surface { unused: f32 }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(0.0); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(0.5, 0.5, 0.5, 1.0); }
fn outline_extent(p: Params, i: VertexInput) -> OutlineExtent { return OutlineExtent(0.1, outline_screen); }
fn outline_color(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(0.0, 1.0, 0.0, 1.0); }
`,
  },
};

const plain = defineShadingModel({
  id: "acme.plain",
  version: 1,
  shader: { library: acme, module: "acme::plain" },
  schema: {},
});

const inked = defineShadingModel({
  id: "acme.inked",
  version: 1,
  shader: { library: acme, module: "acme::inked" },
  schema: {},
  functions: ["outline_extent", "outline_color"],
});

/** Spheres of radius 0.4 at x = -0.7 and 0.7, 10 pixels across, in a 64-pixel View. */
async function twoSpheres(left: ShadingModel, right: ShadingModel, disable: string[] = []) {
  const s = await forwardPlusScene(navigator.gpu, undefined, [left, right], 64, disable);
  const material = (model: ShadingModel) =>
    s.forwardPlus.materials.add(readMaterial({ shadingModel: `${model.id}@1` }, [model]));
  s.add(sphere, material(left), [0.4, 0, 0, -0.7, 0, 0.4, 0, 0, 0, 0, 0.4, 0]);
  s.add(sphere, material(right), [0.4, 0, 0, 0.7, 0, 0.4, 0, 0, 0, 0, 0.4, 0]);
  const pixels = await s.render();
  s.session.device.destroy();
  return { ...s, pixels };
}

test("a third-party Shading Model that defines outline_extent and outline_color gets outlined", async () => {
  const s = await twoSpheres(plain, inked);

  expect(s.graph.snapshot().passes.find((p) => p.id === "camera-1/outline")?.drawBuckets).toEqual({
    "icicle.outline/acme.inked/opaque": 1,
  });
  // Just left of the plain sphere stays clear; just left of the inked one is its green outline.
  expect(s.pixel(s.pixels, 1, 32)).toEqual([0, 0, 0, 255]);
  const [r = 0, g = 0] = s.pixel(s.pixels, 37, 32);
  expect(g).toBeGreaterThan(r + 100);
});

test("with icicle.outline disabled no outline is drawn and every other pixel stays the same", async () => {
  const on = await twoSpheres(plain, inked);
  const off = await twoSpheres(plain, inked, ["icicle.outline"]);

  const changed = Array.from({ length: 64 * 64 }, (_, i) => i).filter(
    (i) => on.pixels.slice(4 * i, 4 * i + 4).join() !== off.pixels.slice(4 * i, 4 * i + 4).join(),
  );
  expect(changed.length).toBeGreaterThan(0);
  // What the outline covered is background again, and nothing else moved.
  expect(new Set(changed.map((i) => off.pixels.slice(4 * i, 4 * i + 4).join()))).toEqual(
    new Set(["0,0,0,255"]),
  );
  expect(off.graph.snapshot().passes.map((p) => p.id)).not.toContain("camera-1/outline");
});
