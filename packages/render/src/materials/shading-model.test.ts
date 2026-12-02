import {
  enumOf,
  type Fields,
  f32,
  mat4x4f,
  type Nullable,
  vec2f,
  vec3f,
  vec4f,
} from "@icicle-engine/core";
import { expect, expectTypeOf, test } from "vitest";
import {
  defineShadingModel,
  type MaterialParams,
  materialTableLibrary,
  param,
  ShaderLibraries,
  texture,
} from "../index.ts";

const library = { name: "acme_hair", edition: "2026_pre", modules: { "./hair.wesl": "" } };

const hair = defineShadingModel({
  id: "acme.hair",
  version: 1,
  shader: { library, module: "acme_hair::hair" },
  schema: {
    shift: param(f32, { default: 0, min: -1, max: 1, doc: "Highlight shift along the tangent." }),
    baseColor: vec3f,
    tiling: param(vec2f, { default: [1, 1] }),
    highlight: param(enumOf("single", "double"), { default: "double" }),
    baseColorTexture: texture,
  },
});

test("a Material Schema is laid out by the Component Schema rules", () => {
  expect(hair.layout).toEqual({
    size: 48,
    align: 16,
    offsets: { shift: 0, baseColor: 16, tiling: 32, highlight: 40, baseColorTexture: 44 },
  });
});

test("a vec4 param after a scalar starts on the next 16-byte row", () => {
  const model = defineShadingModel({
    id: "acme.flat",
    version: 1,
    shader: { library, module: "acme_hair::hair" },
    schema: { cutoff: f32, color: vec4f },
  });

  expect(model.layout.offsets).toEqual({ cutoff: 0, color: 16 });
  expect(model.layout.size).toBe(32);
});

test("the Material Schema generates a Params struct that shaders import from <id>_params", () => {
  const libraries = new ShaderLibraries();
  libraries.register(hair.params);
  libraries.register(materialTableLibrary);
  libraries.register({
    name: "acme_main",
    edition: "2026_pre",
    modules: {
      "./main.wesl": `
import acme_hair_params::{Params, load};
@compute @workgroup_size(1) fn main() { let p: Params = load(0u); }
`,
    },
  });

  const { code } = libraries.link({
    root: "acme_main::main",
    tier: "T1",
    constants: { materials_group: 0, materials_binding: 0 },
  });

  expect(code).toContain(`struct Params {
  shift: f32,
  base_color: vec3f,
  tiling: vec2f,
  highlight: u32,
  base_color_texture: u32,
}`);
});

test("a Material Schema holds only scalars, vectors, enums and textures", () => {
  expect(() =>
    defineShadingModel<Fields>({ ...hair, id: "acme.skinned", schema: { bone: mat4x4f } }),
  ).toThrow(/"bone" of acme.skinned .*scalar, vector, enum or texture/);
});

test("two params that share a WGSL name are rejected", () => {
  expect(() =>
    defineShadingModel<Fields>({
      ...hair,
      id: "acme.twin",
      schema: { baseColor: vec3f, base_color: vec3f },
    }),
  ).toThrow(/baseColor.*base_color.*base_color/);
});

test("switches that make more than 8 combinations are rejected", () => {
  const three = { ...hair, switches: ["anisotropic", "rim", "sparkle"] };
  expect(defineShadingModel(three).switches).toEqual(three.switches);

  expect(() => defineShadingModel({ ...three, switches: [...three.switches, "wet"] })).toThrow(
    /acme.hair declares 4 switches, which make 16 combinations; at most 8 are allowed/,
  );
});

test("a Material's params are typed by its Material Schema", () => {
  expectTypeOf<MaterialParams<typeof hair.schema>>().toEqualTypeOf<{
    shift: number;
    baseColor: [number, number, number];
    tiling: [number, number];
    highlight: "single" | "double";
    baseColorTexture: Nullable<string>;
  }>();
});

test("the params library is named after the id in snake case", () => {
  const model = defineShadingModel<Fields>({ ...hair, id: "icicle.positionOnly", schema: {} });

  expect(model.params.name).toBe("icicle_position_only_params");
});

test("ids that derive the same params library name cannot both be linked", () => {
  const libraries = new ShaderLibraries();
  libraries.register(defineShadingModel<Fields>({ ...hair, id: "acme.a_b", schema: {} }).params);

  expect(() =>
    libraries.register(defineShadingModel<Fields>({ ...hair, id: "acme.a.b", schema: {} }).params),
  ).toThrow("Shader Library acme_a_b_params is already registered.");
});

test("a texture param stores no texture as handle 0 and leaves references to the Material Table", () => {
  const buffer = new ArrayBuffer(8);
  const words = {
    f32: new Float32Array(buffer),
    u32: new Uint32Array(buffer).fill(9),
    i32: new Int32Array(buffer),
  };

  texture.write(words, 1, null);

  expect(Array.from(words.u32)).toEqual([9, 0]);
  expect(texture.read(words, 1)).toBeNull();
  expect(() => texture.write(words, 1, "icicle.texture:rocks.png")).toThrow(/Texture Handle/);
});

test("a Shading Model whose module declares its own binding is rejected", () => {
  const boundLibrary = {
    name: "acme_bound",
    edition: "2026_pre" as const,
    modules: { "./bound.wesl": "@group(3) @binding(0) var<uniform> extra: vec4f;" },
  };
  expect(() =>
    defineShadingModel({
      id: "acme.bound",
      shader: { library: boundLibrary, module: "acme_bound::bound" },
      schema: {},
    }),
  ).toThrow(/acme\.bound declares a binding in acme_bound::bound/);
});
