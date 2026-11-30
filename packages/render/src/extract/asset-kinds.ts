import {
  type DefinedAssetKind,
  defineAssetKind,
  definePlugin,
  type JsonObject,
  type JsonValue,
  materialSuffix,
  type Optional,
  type Plugin,
  parseAsset,
  type Registry,
  tomlText,
  vfxSuffix,
} from "@icicle-engine/core";
import { pbrShadingModel, unlitShadingModel } from "../forward-plus/shading-models.ts";
import {
  type Material,
  materialJsonSchema,
  readMaterial,
  writeMaterial,
} from "../materials/material.ts";
import { baseOf, defaultOf, texture } from "../materials/material-schema.ts";
import { type ShadingModel, ShadingModelKind } from "../materials/shading-model.ts";
import {
  readVfxEffect,
  type VfxEffect,
  vfxJsonSchema,
  writeVfxEffect,
} from "../particles/vfx-asset.ts";
import { type BakedMesh, decodeBakedMesh } from "../pools/baked-mesh.ts";
import { type BakedTexture, decodeBakedTexture } from "../textures/baked-texture.ts";
import { textureThumbnailer } from "./thumbnails.ts";

/** The Asset Kind `icicle.mesh`: a Baked Mesh; it loads each Section's default Material with it. */
export const MeshAssetKind: DefinedAssetKind<BakedMesh> = defineAssetKind<BakedMesh>({
  id: "icicle.mesh",
  bakedVersion: 4,
  look: { label: "Mesh", icon: "mesh", hue: "mesh" },
  decode(bytes, ctx) {
    const mesh = decodeBakedMesh(bytes);
    for (const section of mesh.sections) ctx.load(section.material);
    return mesh;
  },
  describe: ({ morphTargets }) => ({
    ...(morphTargets && {
      morphTargets: morphTargets.map(({ name, weight }) => ({ name, weight })),
    }),
  }),
});

/** The Asset Kind `icicle.texture`: a Baked Texture. */
export const TextureAssetKind: DefinedAssetKind<BakedTexture> = defineAssetKind<BakedTexture>({
  id: "icicle.texture",
  look: { label: "Texture", icon: "texture", hue: "texture" },
  decode: (bytes) => decodeBakedTexture(bytes),
});

const shadingModels = (registry: Registry): ShadingModel[] =>
  registry
    .entries(ShadingModelKind)
    .filter((e) => e.enabled)
    .map((e) => e.value);

const utf8Encode = new TextEncoder();

interface ModelFieldInfo {
  readonly textures: readonly string[];
  readonly unevaluated: readonly (readonly [string, unknown])[];
}

const modelFieldCache = new WeakMap<ShadingModel, ModelFieldInfo>();

function fieldInfoOf(model: ShadingModel): ModelFieldInfo {
  let info = modelFieldCache.get(model);
  if (info) return info;
  const textures: string[] = [];
  const unevaluated: [string, unknown][] = [];
  for (const [name, field] of Object.entries(model.schema)) {
    if (baseOf(field) === texture) textures.push(name);
    if ((field.json["x-icicle"] as Optional<JsonObject>)?.evaluated === false) {
      unevaluated.push([name, defaultOf(field)]);
    }
  }
  info = { textures, unevaluated };
  modelFieldCache.set(model, info);
  return info;
}

function sameJsonValue(a: unknown, b: unknown): boolean {
  if (a === b) return true;
  if (Array.isArray(a) && Array.isArray(b)) {
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) if (!sameJsonValue(a[i], b[i])) return false;
    return true;
  }
  return JSON.stringify(a) === JSON.stringify(b);
}

/**
 * The Asset Kind `icicle.material`: a Material as TOML, or JSON as an Importer makes it, checked against its Shading Model's Material
 * Schema; it loads the texture Assets it refers to with it. Scenes hold an anonymous Material
 * inline as its Material JSON.
 */
export const MaterialAssetKind: DefinedAssetKind<Material> = defineAssetKind<Material>({
  id: "icicle.material",
  extensions: [materialSuffix],
  look: { label: "Material", icon: "material", hue: "material" },
  inline: (material, registry) => writeMaterial(material, shadingModels(registry)),
  author(json, registry) {
    const name = (json as JsonObject).shadingModel;
    const id = typeof name === "string" ? name.split("@")[0] : undefined;
    const model = shadingModels(registry).find((m) => m.id === id);
    const schema = model && materialJsonSchema(model);
    return utf8Encode.encode(tomlText(json as JsonObject, schema));
  },
  decode(bytes, ctx) {
    const models = shadingModels(ctx.registry);
    const material = readMaterial(parseAsset(materialSuffix, ctx.path, bytes), models);
    const model = models.find((m) => m.id === material.shadingModel);
    if (!model) return material;
    const { textures, unevaluated: unevaluatedFields } = fieldInfoOf(model);
    for (const name of textures) {
      const ref = material.params[name];
      if (typeof ref === "string" && ref.startsWith("icicle.texture:")) ctx.load(ref);
    }
    const unevaluated: string[] = [];
    for (const [name, def] of unevaluatedFields) {
      if (!sameJsonValue(material.params[name], def)) unevaluated.push(`params.${name}`);
    }
    if (unevaluated.length > 0) {
      ctx.warn(
        `${model.id}@${model.version} does not evaluate ${unevaluated.join(", ")} yet; they are kept but change nothing.`,
      );
    }
    return material;
  },
});

/**
 * The Asset Kind `icicle.vfx`: a VFX Effect as TOML, loading referenced textures and meshes;
 * asset.info shows its canonical JSON, every default filled in.
 */
export const VfxAssetKind: DefinedAssetKind<VfxEffect> = defineAssetKind<VfxEffect>({
  id: "icicle.vfx",
  extensions: [vfxSuffix],
  look: { label: "VFX Effect", icon: "vfx", hue: "vfx" },
  inline: (effect) => writeVfxEffect(effect),
  describe: (effect) => writeVfxEffect(effect),
  author: (json: JsonValue) =>
    utf8Encode.encode(tomlText(writeVfxEffect(readVfxEffect(json)), vfxJsonSchema)),
  decode(bytes, ctx) {
    const effect = readVfxEffect(parseAsset(vfxSuffix, ctx.path, bytes));
    for (const emitter of effect.emitters) {
      const { texture, mesh } = emitter.render;
      if (texture?.startsWith("icicle.texture:")) ctx.load(texture);
      if (mesh?.startsWith("icicle.mesh:")) ctx.load(mesh);
    }
    return effect;
  },
});

/** The Asset Kinds of Meshes, Textures, Materials and VFX Effects, the Shading Models `icicle.pbr` and `icicle.unlit`, and the Texture Thumbnailer. */
export const RenderAssetsPlugin: Plugin = definePlugin({
  name: "icicle.renderAssets",
  register: [
    MeshAssetKind,
    TextureAssetKind,
    MaterialAssetKind,
    VfxAssetKind,
    textureThumbnailer,
    pbrShadingModel,
    unlitShadingModel,
  ],
});
