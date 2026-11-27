import {
  AppBuildError,
  createApp,
  createRegistryBuilder,
  definePlugin,
  enumOf,
  type Fields,
  f32,
  replace,
  vec3f,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import {
  defineShadingModel,
  MaterialPassKind,
  type ShadingModel,
  ShadingModelKind,
} from "../index.ts";

const library = { name: "acme_hair", edition: "2026_pre", modules: {} };

const hair = defineShadingModel({
  id: "acme.hair",
  version: 1,
  shader: { library, module: "acme_hair" },
  schema: { shift: f32, highlight: enumOf("single", "double") },
  switches: ["anisotropic"],
  functions: ["coverage"],
});

function replaceHair(replacement: ShadingModel) {
  const builder = createRegistryBuilder({ requires: { game: ["acme.hair"] } });
  builder.add("acme.hair", ShadingModelKind, hair);
  builder.replace("game", ShadingModelKind, "acme.hair", replacement);
  return () => builder.build();
}

test("a Shading Model is replaced by id with one whose Material Schema keeps every param", () => {
  const brighter = defineShadingModel<Fields>({
    ...hair,
    shader: { library, module: "game::hair" },
    schema: { ...hair.schema, sparkle: vec3f },
  });

  const [entry] = replaceHair(brighter)().entries(ShadingModelKind);

  expect(entry?.value).toBe(brighter);
  expect(entry?.overriddenBy).toBe("game");
});

test("a replacement that would break existing Materials is rejected with every reason", () => {
  const broken = defineShadingModel<Fields>({
    ...hair,
    version: 2,
    schema: { shift: vec3f, highlight: enumOf("double", "single") },
    switches: [],
    functions: [],
  });

  expect(replaceHair(broken)).toThrow(AppBuildError);
  expect(replaceHair(broken)).toThrow(
    'Plugin "game" cannot replace icicle.shadingModel "acme.hair": it is version 2, not 1; ' +
      'param "shift" is vec3f instead of f32; param "highlight" changes its enum values; ' +
      'it lacks switch "anisotropic"; it lacks shading function "coverage".',
  );
  expect(replaceHair(defineShadingModel<Fields>({ ...hair, schema: { shift: f32 } }))).toThrow(
    'it lacks param "highlight"',
  );
});

test("a replacement keeps every params migration, so older Material JSON still loads", () => {
  const migrated = defineShadingModel<Fields>({ ...hair, version: 2, migrate: { 1: (p) => p } });
  const replace = (replacement: ShadingModel) => () => {
    const builder = createRegistryBuilder({ requires: { game: ["acme.hair"] } });
    builder.add("acme.hair", ShadingModelKind, migrated);
    builder.replace("game", ShadingModelKind, "acme.hair", replacement);
    return builder.build();
  };

  expect(replace(defineShadingModel<Fields>({ ...migrated, migrate: {} }))).toThrow(
    "it lacks the params migration from version 1",
  );
  expect(
    replace(defineShadingModel<Fields>({ ...migrated, migrate: { 1: () => ({}) } })),
  ).not.toThrow();
});

test("a Shading Model's version must be a positive integer", () => {
  const builder = createRegistryBuilder();
  builder.add("acme.hair", ShadingModelKind, defineShadingModel({ ...hair, version: 0 }));

  expect(() => builder.build()).toThrow("its version must be a positive integer, not 0");
});

test("Material Passes are only ever added", () => {
  const pass = { id: "acme.outline" };
  const builder = createRegistryBuilder({ requires: { game: ["acme.outline"] } });
  builder.add("acme.outline", MaterialPassKind, pass);
  builder.replace("game", MaterialPassKind, "acme.outline", pass);

  expect(() => builder.build()).toThrow(/cannot replace icicle.materialPass "acme.outline"/);
});

test("defineShadingModel defaults version to 1 and self-registers and replaces via Plugin.register", () => {
  const simple = defineShadingModel({
    id: "acme.simple",
    shader: { library, module: "acme_hair" },
    schema: { tint: vec3f },
  });
  expect(simple.version).toBe(1);

  const upgraded = defineShadingModel<Fields>({
    ...simple,
    shader: { library, module: "game::simple" },
    schema: { ...simple.schema, glow: f32 },
  });
  const base = definePlugin({ name: "acme.simple", register: [simple] });
  const game = definePlugin({
    name: "game",
    requires: [base],
    register: [replace(simple, upgraded)],
  });
  const app = createApp({ plugins: [game] });

  const [entry] = app.registry.entries(ShadingModelKind);
  expect(entry?.id).toBe("acme.simple");
  expect(entry?.value).toBe(upgraded);
  expect(entry?.overriddenBy).toBe("game");
});
