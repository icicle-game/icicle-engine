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

test("a header holds the Draw Buckets of at most six Material Passes", () => {
  const seven = Array.from({ length: 7 }, (_, i) => ({ id: `acme.pass${i}` }));

  expect(
    () => new MaterialTable({ models: [hair], passes: seven, textures: new TextureTable() }),
  ).toThrow(/7 Material Passes.*at most 6/);
});
