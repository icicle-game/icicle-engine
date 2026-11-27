import { definePlugin, type Plugin } from "@icicle-engine/core";
import { gltfImporter } from "./gltf-importer.ts";
import { imageImporter } from "./image-importer.ts";
import { gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper } from "./material-mappers.ts";

/** The engine's Importers and Material Mappers; register it in development and in `bake`, not in release builds. */
export const ImportersPlugin: Plugin = definePlugin({
  name: "icicle.importers",
  register: [imageImporter, gltfImporter, gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper],
});
