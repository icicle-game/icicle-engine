import { f32 } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { TextureTable } from "../textures/texture-table.ts";
import { readMaterial } from "./material.ts";
import type { MaterialPass } from "./material-pass.ts";
import { texture } from "./material-schema.ts";
import { MaterialTable } from "./material-table.ts";
import { defineShadingModel } from "./shading-model.ts";

const hair = defineShadingModel({
  id: "acme.hair",
  version: 1,
  shader: { library: { name: "acme_hair", edition: "2026_pre", modules: {} }, module: "acme_hair" },
  schema: { shift: f32, baseColorTexture: texture },
  switches: ["anisotropic"],
  functions: ["coverage"],
});

const passes: MaterialPass[] = [
  { id: "icicle.prepass", positionOnly: true },
  { id: "icicle.opaque" },
];

const table = (): MaterialTable =>
  new MaterialTable({ models: [hair], passes, textures: new TextureTable() });

const material = (json: object) => readMaterial({ shadingModel: "acme.hair@1", ...json }, [hair]);

test("a Material keeps its slot while others come and go, and a freed slot is reused", () => {
  const materials = table();
  const [a, b, c] = [0, 1, 2].map((shift) => materials.add(material({ params: { shift } })));

  materials.remove(b ?? -1);
  materials.set(a ?? -1, material({ params: { shift: 5 } }));
  const d = materials.add(material({}));

  expect([a, b, c, d]).toEqual([0, 1, 2, 1]);
});

test("Draw Buckets are numbered densely by first appearance and do not grow with Materials", () => {
  const few = table();
  const many = table();
  const kinds = [
    material({}),
    material({ renderState: { alphaMode: "mask" } }),
    material({ switches: { anisotropic: true } }),
  ];

  for (const m of kinds) few.add(m);
  for (let i = 0; i < 300; i++) for (const m of kinds) many.add(m);

  expect(many.drawBuckets).toEqual(few.drawBuckets);
  expect(few.drawBuckets).toEqual([
    "icicle.prepass/icicle.positionOnly/opaque",
    "icicle.opaque/acme.hair/opaque",
    "icicle.prepass/acme.hair/mask",
    "icicle.opaque/acme.hair/mask",
    "icicle.opaque/acme.hair+anisotropic/opaque",
  ]);
});

test("a Material of an unknown Shading Model is rejected", () => {
  expect(() => table().add({ ...material({}), shadingModel: "acme.fur" })).toThrow(
    /acme\.fur.*not registered/,
  );
});

test("a header holds the Draw Buckets of at most five Material Passes", () => {
  const six = Array.from({ length: 6 }, (_, i) => ({ id: `acme.pass${i}` }));

  expect(
    () => new MaterialTable({ models: [hair], passes: six, textures: new TextureTable() }),
  ).toThrow(/6 Material Passes.*at most 5/);
});

test("bucketsVersion increments when slots change and drawBuckets stays stable between additions", () => {
  const materials = table();
  const v0 = materials.bucketsVersion;
  const slot = materials.add(material({}));
  const v1 = materials.bucketsVersion;
  expect(v1).toBeGreaterThan(v0);
  const buckets = materials.drawBuckets;
  expect(materials.drawBuckets).toBe(buckets);

  materials.set(slot, material({ renderState: { alphaMode: "mask" } }));
  const v2 = materials.bucketsVersion;
  expect(v2).toBeGreaterThan(v1);

  materials.remove(slot);
  expect(materials.bucketsVersion).toBeGreaterThan(v2);
});

test("drawBucketSpecs exposes structured specs aligned with drawBuckets", () => {
  const materials = table();
  materials.add(material({}));
  materials.add(
    material({
      renderState: { alphaMode: "mask", doubleSided: true },
      switches: { anisotropic: true },
    }),
  );

  expect(materials.drawBucketSpecs.map((spec) => spec.key)).toEqual(materials.drawBuckets);
  expect(materials.drawBucketSpecs).toEqual([
    {
      key: "icicle.prepass/icicle.positionOnly/opaque",
      passId: "icicle.prepass",
      modelId: "icicle.positionOnly",
      positionOnly: true,
      switches: [],
      alphaMode: "opaque",
      doubleSided: false,
    },
    {
      key: "icicle.opaque/acme.hair/opaque",
      passId: "icicle.opaque",
      modelId: "acme.hair",
      positionOnly: false,
      switches: [],
      alphaMode: "opaque",
      doubleSided: false,
    },
    {
      key: "icicle.prepass/acme.hair+anisotropic/mask,doubleSided",
      passId: "icicle.prepass",
      modelId: "acme.hair",
      positionOnly: false,
      switches: ["anisotropic"],
      alphaMode: "mask",
      doubleSided: true,
    },
    {
      key: "icicle.opaque/acme.hair+anisotropic/mask,doubleSided",
      passId: "icicle.opaque",
      modelId: "acme.hair",
      positionOnly: false,
      switches: ["anisotropic"],
      alphaMode: "mask",
      doubleSided: true,
    },
  ]);
});

test("a Material Table rejects a Shading Model whose shader module declares a binding", () => {
  const boundLibrary = {
    name: "acme_bound",
    edition: "2026_pre" as const,
    modules: { "./bound.wesl": "@group(3) @binding(0) var<uniform> extra: vec4f;" },
  };
  const withBinding = { ...hair, shader: { library: boundLibrary, module: "acme_bound::bound" } };
  expect(
    () => new MaterialTable({ models: [withBinding], passes, textures: new TextureTable() }),
  ).toThrow(/acme\.hair declares a binding in acme_bound::bound/);
});
