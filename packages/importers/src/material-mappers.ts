import {
  type DefinedEntry,
  type JsonObject,
  type JsonValue,
  type MaterialMapContext,
  type MaterialMapper,
  MaterialMapperKind,
  type Optional,
} from "@icicle-engine/core";

const objectOf = (v: unknown): JsonObject =>
  typeof v === "object" && v !== null && !Array.isArray(v) ? (v as JsonObject) : {};

/** Drops the fields the source left out, so the Material takes the Shading Model's defaults. */
const present = (params: Record<string, Optional<JsonValue>>): JsonObject =>
  Object.fromEntries(Object.entries(params).filter(([, v]) => v !== undefined)) as JsonObject;

/** 1 when a glTF texture reference reads the second UV set; Shading Models take it as `<texture>TexCoord`. */
const texCoord = (info: unknown) => (objectOf(info).texCoord === 1 ? 1 : undefined);

const alphaModes: ReadonlyMap<string, string> = new Map([
  ["OPAQUE", "opaque"],
  ["MASK", "mask"],
]);

function renderState(m: JsonObject, ctx: MaterialMapContext): JsonObject {
  const mode = typeof m.alphaMode === "string" ? m.alphaMode : "OPAQUE";
  if (!alphaModes.has(mode)) ctx.warn(`alphaMode ${mode} is not supported; drawn as opaque.`);
  return {
    alphaMode: alphaModes.get(mode) ?? "opaque",
    alphaCutoff: typeof m.alphaCutoff === "number" ? m.alphaCutoff : 0.5,
    doubleSided: m.doubleSided === true,
  };
}

/** The base color, normal and emissive fields every glTF material has, by their glTF names. */
function baseParams(m: JsonObject, ctx: MaterialMapContext): JsonObject {
  const pbr = objectOf(m.pbrMetallicRoughness);
  const strength = objectOf(
    objectOf(m.extensions).KHR_materials_emissive_strength,
  ).emissiveStrength;
  const emissive = m.emissiveFactor as Optional<number[]>;
  return present({
    baseColorFactor: pbr.baseColorFactor,
    baseColorTexture: ctx.texture(pbr.baseColorTexture, "srgb"),
    baseColorTextureTexCoord: texCoord(pbr.baseColorTexture),
    normalTexture: ctx.texture(m.normalTexture, "linear"),
    normalTextureTexCoord: texCoord(m.normalTexture),
    normalTextureScale: objectOf(m.normalTexture).scale,
    emissiveFactor:
      emissive && typeof strength === "number" ? emissive.map((c) => c * strength) : emissive,
    emissiveTexture: ctx.texture(m.emissiveTexture, "srgb"),
    emissiveTextureTexCoord: texCoord(m.emissiveTexture),
  });
}

/** glTF metallic-roughness materials, and those no other Mapper claims, as `icicle.pbr`. */
export const gltfPbrMapper: MaterialMapper &
  DefinedEntry<MaterialMapper, "add" | "replace" | "disable"> = MaterialMapperKind.define({
  id: "icicle.gltf.pbr",
  version: 1,
  extension: "",
  map(m, ctx) {
    const pbr = objectOf(m.pbrMetallicRoughness);
    const params = present({
      ...baseParams(m, ctx),
      metallicFactor: pbr.metallicFactor,
      roughnessFactor: pbr.roughnessFactor,
      metallicRoughnessTexture: ctx.texture(pbr.metallicRoughnessTexture, "linear"),
      metallicRoughnessTextureTexCoord: texCoord(pbr.metallicRoughnessTexture),
      occlusionTexture: ctx.texture(m.occlusionTexture, "linear"),
      occlusionTextureTexCoord: texCoord(m.occlusionTexture),
      occlusionStrength: objectOf(m.occlusionTexture).strength,
    });
    return { shadingModel: "icicle.pbr@1", params, renderState: renderState(m, ctx) };
  },
});

/** `KHR_materials_unlit` materials as `icicle.unlit`. */
export const gltfUnlitMapper: MaterialMapper &
  DefinedEntry<MaterialMapper, "add" | "replace" | "disable"> = MaterialMapperKind.define({
  id: "icicle.gltf.unlit",
  version: 1,
  extension: "KHR_materials_unlit",
  map(m, ctx) {
    const pbr = objectOf(m.pbrMetallicRoughness);
    const params = present({
      baseColorFactor: pbr.baseColorFactor,
      baseColorTexture: ctx.texture(pbr.baseColorTexture, "srgb"),
      baseColorTextureTexCoord: texCoord(pbr.baseColorTexture),
    });
    return { shadingModel: "icicle.unlit@1", params, renderState: renderState(m, ctx) };
  },
});

// MToon 1.0 fields that `icicle.toon` takes by the same name.
const mtoonValues = [
  "shadeColorFactor",
  "shadingShiftFactor",
  "shadingToonyFactor",
  "giEqualizationFactor",
  "matcapFactor",
  "parametricRimColorFactor",
  "parametricRimFresnelPowerFactor",
  "parametricRimLiftFactor",
  "rimLightingMixFactor",
  "outlineWidthMode",
  "outlineWidthFactor",
  "outlineColorFactor",
  "outlineLightingMixFactor",
  "uvAnimationScrollXSpeedFactor",
  "uvAnimationScrollYSpeedFactor",
  "uvAnimationRotationSpeedFactor",
];
const mtoonTextures: Record<string, "srgb" | "linear"> = {
  shadeMultiplyTexture: "srgb",
  shadingShiftTexture: "linear",
  matcapTexture: "srgb",
  rimMultiplyTexture: "srgb",
  outlineWidthMultiplyTexture: "linear",
  uvAnimationMaskTexture: "linear",
};

/** VRM 1.0 `VRMC_materials_mtoon` materials as `icicle.toon`, field for field. */
export const vrmMToonMapper: MaterialMapper &
  DefinedEntry<MaterialMapper, "add" | "replace" | "disable"> = MaterialMapperKind.define({
  id: "icicle.vrm.mtoon",
  version: 1,
  extension: "VRMC_materials_mtoon",
  map(m, ctx) {
    const mtoon = objectOf(objectOf(m.extensions).VRMC_materials_mtoon);
    const params: Record<string, Optional<JsonValue>> = { ...baseParams(m, ctx) };
    for (const name of mtoonValues) params[name] = mtoon[name];
    for (const [name, colorSpace] of Object.entries(mtoonTextures)) {
      params[name] = ctx.texture(mtoon[name], colorSpace);
    }
    params.shadeMultiplyTextureTexCoord = texCoord(mtoon.shadeMultiplyTexture);
    params.shadingShiftTextureScale = objectOf(mtoon.shadingShiftTexture).scale;
    if (mtoon.transparentWithZWrite === true || Number(mtoon.renderQueueOffsetNumber ?? 0) !== 0) {
      ctx.warn("transparentWithZWrite and renderQueueOffsetNumber are not supported; ignored.");
    }
    return {
      shadingModel: "icicle.toon@1",
      params: present(params),
      renderState: renderState(m, ctx),
    };
  },
});
