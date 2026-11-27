import {
  type AssetKind,
  AssetKindKind,
  definePlugin,
  type JsonObject,
  type Optional,
  type Plugin,
  parseDocument,
  type Registry,
  tomlText,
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
import { type BakedMesh, decodeBakedMesh } from "../pools/baked-mesh.ts";
import { type BakedTexture, decodeBakedTexture } from "../textures/baked-texture.ts";
import { ThumbnailerKind, textureThumbnailer } from "./thumbnails.ts";

/** The Asset Kind `icicle.mesh`: a Baked Mesh; it loads each Section's default Material with it. */
export const MeshAssetKind: AssetKind<BakedMesh> = {
  id: "icicle.mesh",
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
};

/** The Asset Kind `icicle.texture`: a Baked Texture. */
export const TextureAssetKind: AssetKind<BakedTexture> = {
  id: "icicle.texture",
  decode: (bytes) => decodeBakedTexture(bytes),
};

const shadingModels = (registry: Registry): ShadingModel[] =>
  registry
    .entries(ShadingModelKind)
    .filter((e) => e.enabled)
    .map((e) => e.value);

/**
 * The Asset Kind `icicle.material`: a Material as TOML or JSON text, checked against its Shading Model's Material
 * Schema; it loads the texture Assets it refers to with it. Scenes hold an anonymous Material
 * inline as its Material JSON.
 */
export const MaterialAssetKind: AssetKind<Material> = {
  id: "icicle.material",
  extensions: [".imaterial"],
  inline: (material, registry) => writeMaterial(material, shadingModels(registry)),
  author(json, registry) {
    const name = (json as JsonObject).shadingModel;
    const id = typeof name === "string" ? name.split("@")[0] : undefined;
    const model = shadingModels(registry).find((m) => m.id === id);
    const schema = model && materialJsonSchema(model);
    return new TextEncoder().encode(tomlText(json as JsonObject, schema));
  },
  decode(bytes, ctx) {
    const models = shadingModels(ctx.registry);
    const material = readMaterial(parseDocument(new TextDecoder().decode(bytes)), models);
    const model = models.find((m) => m.id === material.shadingModel);
    const unevaluated: string[] = [];
    for (const [name, field] of Object.entries(model?.schema ?? {})) {
      const ref = material.params[name];
      if (
        baseOf(field) === texture &&
        typeof ref === "string" &&
        ref.startsWith("icicle.texture:")
      ) {
        ctx.load(ref);
      }
      const evaluated = (field.json["x-icicle"] as Optional<JsonObject>)?.evaluated !== false;
      if (!evaluated && JSON.stringify(ref) !== JSON.stringify(defaultOf(field))) {
        unevaluated.push(`params.${name}`);
      }
    }
    if (model && unevaluated.length > 0) {
      ctx.warn(
        `${model.id}@${model.version} does not evaluate ${unevaluated.join(", ")} yet; they are kept but change nothing.`,
      );
    }
    return material;
  },
};

/** The Asset Kinds of Meshes, Textures and Materials, the Shading Models `icicle.pbr` and `icicle.unlit`, and the Texture Thumbnailer. */
export const RenderAssetsPlugin: Plugin = definePlugin({
  name: "icicle.renderAssets",
  build(app) {
    for (const kind of [MeshAssetKind, TextureAssetKind, MaterialAssetKind]) {
      app.add(AssetKindKind, kind as AssetKind);
    }
    app.add(ThumbnailerKind, textureThumbnailer);
    for (const model of [pbrShadingModel, unlitShadingModel] as ShadingModel[]) {
      app.add(ShadingModelKind, model);
    }
  },
});
