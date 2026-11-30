import { f32 } from "@icicle-engine/core";
import type { CapabilityTier, RenderFeature } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { readMaterial } from "../materials/material.ts";
import { defineShadingModel } from "../materials/shading-model.ts";
import { forwardPlusScene as scene, sphere, square } from "../test/forward-plus-scene.ts";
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
    "./cut.wesl": `
import acme_cut_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(vec3f(0.5)); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(s.color, 1.0); }
@if(acme_cut_dither) fn coverage(p: Params, i: SurfaceInput) -> f32 { return fract(i.uv0.x * 8.0); }
@if(!acme_cut_dither) fn coverage(p: Params, i: SurfaceInput) -> f32 { return 1.0; }
`,
  },
};

/** Its one switch changes only the alpha-tested coverage, which opaque Materials never run. */
const cut = defineShadingModel({
  id: "acme.cut",
  version: 1,
  shader: { library: acme, module: "acme::cut" },
  schema: {},
  switches: ["dither"],
  functions: ["coverage"],
});

const cutMaterial = (dither: boolean, alphaMode: "opaque" | "mask") =>
  readMaterial({ shadingModel: "acme.cut@1", switches: { dither }, renderState: { alphaMode } }, [
    cut,
  ]);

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

test("Draw Buckets whose shaders link the same with the same Render State share one GPURenderPipeline", async () => {
  const s = await scene(navigator.gpu, "T1", [cut]);
  for (const [x, dither, alphaMode] of [
    [-2, false, "opaque"],
    [2, true, "opaque"],
    [-2, false, "mask"],
    [2, true, "mask"],
  ] as const) {
    s.add(square, s.forwardPlus.materials.add(cutMaterial(dither, alphaMode)), x);
  }
  await s.render();
  const pipeline = (drawBucket: string) =>
    new Map(s.session.pipelines.entries()).get(`${drawBucket}/T1`)?.pipeline;
  s.session.device.destroy();

  const opaque = pipeline("icicle.opaque/acme.cut/opaque");
  expect(opaque).toBeInstanceOf(GPURenderPipeline);
  expect(pipeline("icicle.opaque/acme.cut+dither/opaque")).toBe(opaque);
  // The opaque pass draws where the prepass depth is equal, so it runs no alpha test either.
  expect(pipeline("icicle.opaque/acme.cut/mask")).toBe(opaque);
  expect(pipeline("icicle.opaque/acme.cut+dither/mask")).toBe(opaque);
  // The prepass alpha-tests mask Materials, so there the switch changes the code.
  const prepass = pipeline("icicle.prepass/acme.cut/mask");
  expect(prepass).toBeInstanceOf(GPURenderPipeline);
  expect(pipeline("icicle.prepass/acme.cut+dither/mask")).toBeInstanceOf(GPURenderPipeline);
  expect(pipeline("icicle.prepass/acme.cut+dither/mask")).not.toBe(prepass);
});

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

test("each Draw Bucket has room for just the Clusters of its Materials' instances, following a Material to another Shading Model", async () => {
  const s = await scene(navigator.gpu, undefined, [flat, pbrShadingModel]);
  const pbr = () => readMaterial({ shadingModel: "icicle.pbr@1" }, [pbrShadingModel]);
  const flatMaterial = s.forwardPlus.materials.add(
    readMaterial({ shadingModel: "acme.flat@1" }, [flat]),
  );
  for (const x of [-2, 0, 2]) s.add(square, flatMaterial, x);
  s.add(sphere, s.forwardPlus.materials.add(pbr()));
  const capacities = async () => {
    await s.render();
    const visible = s.graph
      .snapshot()
      .resources.find((r) => r.name === "camera-1/icicle.visibleClusters");
    const buckets = s.forwardPlus.drawBuckets().map((b) => [b.drawBucket, b.capacity]);
    return { buckets: Object.fromEntries(buckets), bytes: visible?.size };
  };
  const before = await capacities();
  s.forwardPlus.materials.set(flatMaterial, pbr());
  const after = await capacities();
  s.session.device.destroy();

  expect(before).toEqual({
    buckets: {
      "icicle.prepass/icicle.positionOnly/opaque": 4,
      "icicle.shadow/icicle.positionOnly/opaque": 4,
      "icicle.opaque/acme.flat/opaque": 3,
      "icicle.opaque/icicle.pbr/opaque": 1,
    },
    bytes: [8 * 16],
  });
  expect(after).toEqual({
    buckets: {
      "icicle.prepass/icicle.positionOnly/opaque": 4,
      "icicle.shadow/icicle.positionOnly/opaque": 4,
      "icicle.opaque/acme.flat/opaque": 0,
      "icicle.opaque/icicle.pbr/opaque": 4,
    },
    bytes: [8 * 16],
  });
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
  s.frame.time = 0.5;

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

/** Renders a square that samples an image; pixel (4, 4) and the passes that ran. */
async function drawnWith(
  tier: CapabilityTier,
  disable: readonly string[],
  replace: readonly RenderFeature[],
) {
  const s = await scene(navigator.gpu, tier, [pbrShadingModel], 8, disable, replace);
  const image = { baseColorTexture: "icicle.image:0" };
  s.add(
    square,
    s.forwardPlus.materials.add(
      readMaterial({ shadingModel: "icicle.pbr@1", params: image }, [pbrShadingModel]),
    ),
  );
  try {
    const pixels = await s.render();
    return {
      pixel: s.pixel(pixels, 4, 4),
      passes: s.graph.snapshot().passes.map((p) => p.id.slice("camera-1/".length)),
    };
  } finally {
    s.session.device.destroy();
  }
}

test.each(["T0", "T1"] as const)(
  "a Render Feature in place of icicle.cull leaves out the occlusion pass and the depth pyramid, at %s",
  async (tier) => {
    const published = [
      "icicle.view",
      "icicle.geometryPool",
      "icicle.instancePool",
      "icicle.prevWorlds",
      "icicle.materials",
      "icicle.texturePages",
      "icicle.drawBuckets",
      "icicle.visibleClusters",
    ];
    const cull: RenderFeature = {
      id: "icicle.cull",
      publishes: published,
      setup(graph) {
        for (const name of published) {
          graph.publish(name, graph.uploadBuffer(name, new Uint32Array(1024)));
        }
      },
    };
    const { pixel, passes } = await drawnWith(tier, [], [cull]);
    expect(pixel).toEqual([0, 0, 0, 255]);
    expect(passes).toContain("prepass");
    expect(passes.filter((id) => /pass2|hzb/.test(id))).toEqual([]);
  },
);

test("without icicle.cull, icicle.prepass names the resource it misses and the Render Feature that publishes it", async () => {
  await expect(drawnWith("T1", ["icicle.cull", "icicle.shadow"], [])).rejects.toThrow(
    'Render Feature "icicle.prepass" reads "icicle.view", but "icicle.cull", which publishes it, is disabled',
  );
});
