import { f32 } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { readMaterial } from "../materials/material.ts";
import { defineShadingModel } from "../materials/shading-model.ts";
import { forwardPlusScene as scene, square } from "../test/forward-plus-scene.ts";
import { pbrShadingModel } from "./shading-models.ts";

const acme = {
  name: "acme",
  edition: "2026_pre",
  modules: {
    "./flat.wesl": `
import acme_flat_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(vec3f(p.level)); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(s.color, 1.0); }
`,
    "./clock.wesl": `
import acme_clock_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
import icicle::frame::time;
struct Surface { unused: f32 }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(0.0); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(vec3f(time()), 1.0); }
`,
  },
};

const flat = defineShadingModel({
  id: "acme.flat",
  version: 1,
  shader: { library: acme, module: "acme::flat" },
  schema: { level: f32 },
});

test.each(["T0", "T1"] as const)(
  "a third-party Shading Model draws through cull, prepass, opaque and tonemap at %s",
  async (tier) => {
    const s = await scene(navigator.gpu, tier, [flat]);
    s.add(
      square,
      s.forwardPlus.materials.add(
        readMaterial({ shadingModel: "acme.flat@1", params: { level: 0.5 } }, [flat]),
      ),
    );

    const pixels = await s.render();
    s.session.device.destroy();

    // 0.5 through PBR Neutral is 0.46, which sRGB-encodes to 181.
    s.pixel(pixels, 4, 4).forEach((v, i) => {
      expect(Math.abs(v - ([181, 181, 181, 255][i] as number))).toBeLessThanOrEqual(2);
    });
    expect(s.pixel(pixels, 0, 0)).toEqual([0, 0, 0, 255]);
  },
);

test("the Graph Snapshot's draws follow Draw Buckets, not Meshes", async () => {
  const s = await scene(navigator.gpu, undefined, [flat, pbrShadingModel]);
  const flatMaterial = s.forwardPlus.materials.add(
    readMaterial({ shadingModel: "acme.flat@1" }, [flat]),
  );
  const opaqueDraws = async () => {
    await s.render();
    return s.graph.snapshot().passes.find((p) => p.id === "camera-1/opaque")?.draws;
  };
  s.add(square, flatMaterial);
  const oneMesh = await opaqueDraws();
  for (const x of [-2, 2, 4]) s.add(square, flatMaterial, x);
  const fourMeshes = await opaqueDraws();
  s.add(
    square,
    s.forwardPlus.materials.add(readMaterial({ shadingModel: "icicle.pbr@1" }, [pbrShadingModel])),
  );
  const twoBuckets = await opaqueDraws();
  s.session.device.destroy();

  expect([oneMesh, fourMeshes, twoBuckets]).toEqual([1, 1, 2]);
});

test("a Shading Model reads the time summed over every Step from icicle::frame", async () => {
  const clock = defineShadingModel({
    id: "acme.clock",
    version: 1,
    shader: { library: acme, module: "acme::clock" },
    schema: {},
  });
  const s = await scene(navigator.gpu, undefined, [clock]);
  s.add(
    square,
    s.forwardPlus.materials.add(readMaterial({ shadingModel: "acme.clock@1" }, [clock])),
  );
  s.forwardPlus.time = 0.5;

  const pixels = await s.render();
  s.session.device.destroy();

  // 0.5 through PBR Neutral sRGB-encodes to 181.
  expect(
    s
      .pixel(pixels, 4, 4)
      .slice(0, 3)
      .map((v) => Math.abs(v - 181) <= 2),
  ).toEqual([true, true, true]);
});
