import { f32 } from "@icicle-engine/core";
import { expect, test } from "vitest";
import {
  defineShadingModel,
  drawBucketSpec,
  type MaterialPass,
  type RenderState,
  readMaterial,
  type ShadingModel,
} from "../index.ts";

const library = { name: "acme_shaders", edition: "2026_pre", modules: {} };

const hair = defineShadingModel({
  id: "acme.hair",
  version: 1,
  shader: { library, module: "acme_shaders::hair" },
  schema: { shift: f32 },
  switches: ["anisotropic", "wet"],
  functions: ["coverage"],
});
const flag = defineShadingModel({
  id: "acme.flag",
  version: 1,
  shader: { library, module: "acme_shaders::flag" },
  schema: { wave: f32 },
  functions: ["coverage", "deform"],
});
const toon = defineShadingModel({
  id: "acme.toon",
  version: 1,
  shader: { library, module: "acme_shaders::toon" },
  schema: { outlineWidth: f32 },
  functions: ["outline_extent", "outline_color"],
  participates: (pass, params) => pass !== "acme.outline" || params.outlineWidth > 0,
});
const models = [hair, flag, toon];

const opaque: MaterialPass = { id: "icicle.opaque" };
const prepass: MaterialPass = { id: "icicle.prepass", positionOnly: true };
const outline: MaterialPass = { id: "acme.outline", requires: ["outline_extent", "outline_color"] };

const material = (
  model: ShadingModel,
  more: { renderState?: Partial<RenderState>; params?: object; switches?: object } = {},
) => readMaterial({ shadingModel: `${model.id}@${model.version}`, ...more }, models);

test("a Draw Bucket key names the Material Pass, the Shading Model with its switches on, and the Render State", () => {
  expect(drawBucketSpec(opaque, hair, material(hair))?.key).toBe("icicle.opaque/acme.hair/opaque");
  expect(
    drawBucketSpec(
      opaque,
      hair,
      material(hair, {
        renderState: { alphaMode: "mask", doubleSided: true },
        switches: { wet: true, anisotropic: true },
      }),
    )?.key,
  ).toBe("icicle.opaque/acme.hair+anisotropic+wet/mask,doubleSided");
});

test("the number of Draw Buckets depends on the combinations in use, not on how many Materials there are", () => {
  const renderStates: Partial<RenderState>[] = [
    { alphaMode: "opaque" },
    { alphaMode: "opaque", doubleSided: true },
    { alphaMode: "mask", alphaCutoff: 0.3 },
    { alphaMode: "mask", doubleSided: true },
  ];
  const bucketsOf = (count: number): Set<string> => {
    const keys = new Set<string>();
    for (let i = 0; i < count; i++) {
      const model = i % 2 === 0 ? hair : flag;
      const params = model === hair ? { shift: i / count } : { wave: i / count };
      const m = material(model, { params, renderState: renderStates[(i >> 1) % 4] ?? {} });
      for (const pass of [opaque, prepass]) keys.add(drawBucketSpec(pass, model, m)?.key ?? "none");
    }
    return keys;
  };

  // opaque: 2 Shading Models × 4 Render States. prepass: the same, except that hair's two opaque
  // Render States share the position-only program with nothing else in use.
  expect(bucketsOf(8).size).toBe(8 + 8);
  expect(bucketsOf(800)).toEqual(bucketsOf(8));
});

test("in a position-only pass, opaque Materials without deform share one program", () => {
  expect(drawBucketSpec(prepass, hair, material(hair))?.key).toBe(
    "icicle.prepass/icicle.positionOnly/opaque",
  );
  expect(drawBucketSpec(prepass, toon, material(toon, { switches: {} }))?.key).toBe(
    "icicle.prepass/icicle.positionOnly/opaque",
  );
  expect(drawBucketSpec(prepass, hair, material(hair, { switches: { wet: true } }))?.key).toBe(
    "icicle.prepass/icicle.positionOnly/opaque",
  );
  expect(
    drawBucketSpec(prepass, hair, material(hair, { renderState: { alphaMode: "mask" } }))?.key,
  ).toBe("icicle.prepass/acme.hair/mask");
  expect(drawBucketSpec(prepass, flag, material(flag))?.key).toBe(
    "icicle.prepass/acme.flag/opaque",
  );
});

test("a Material takes part in a Material Pass only if its Shading Model defines what the pass requires and agrees", () => {
  expect(drawBucketSpec(outline, hair, material(hair))?.key).toBeUndefined();
  expect(
    drawBucketSpec(outline, toon, material(toon, { params: { outlineWidth: 0 } }))?.key,
  ).toBeUndefined();
  expect(
    drawBucketSpec(outline, toon, material(toon, { params: { outlineWidth: 0.01 } }))?.key,
  ).toBe("acme.outline/acme.toon/opaque");
  expect(drawBucketSpec(opaque, toon, material(toon))?.key).toBe("icicle.opaque/acme.toon/opaque");
});

test("drawBucketSpec returns structured fields alongside the canonical key", () => {
  expect(
    drawBucketSpec(
      opaque,
      hair,
      material(hair, {
        renderState: { alphaMode: "mask", doubleSided: true },
        switches: { wet: true, anisotropic: true },
      }),
    ),
  ).toEqual({
    key: "icicle.opaque/acme.hair+anisotropic+wet/mask,doubleSided",
    passId: "icicle.opaque",
    modelId: "acme.hair",
    positionOnly: false,
    switches: ["anisotropic", "wet"],
    alphaMode: "mask",
    doubleSided: true,
  });

  expect(
    drawBucketSpec(
      prepass,
      hair,
      material(hair, { renderState: { doubleSided: true }, switches: { wet: true } }),
    ),
  ).toEqual({
    key: "icicle.prepass/icicle.positionOnly/opaque,doubleSided",
    passId: "icicle.prepass",
    modelId: "icicle.positionOnly",
    positionOnly: true,
    switches: [],
    alphaMode: "opaque",
    doubleSided: true,
  });

  expect(drawBucketSpec(prepass, flag, material(flag))).toEqual({
    key: "icicle.prepass/acme.flag/opaque",
    passId: "icicle.prepass",
    modelId: "acme.flag",
    positionOnly: false,
    switches: [],
    alphaMode: "opaque",
    doubleSided: false,
  });

  expect(drawBucketSpec(outline, hair, material(hair))).toBeUndefined();
});
