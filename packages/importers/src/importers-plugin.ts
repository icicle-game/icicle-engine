import { definePlugin, ImporterKind, type Plugin } from "@icicle-engine/core";
import { imageImporter } from "./image-importer.ts";

/** The engine's Importers; register it in development and in `bake`, not in release builds. */
export const ImportersPlugin: Plugin = definePlugin({
  name: "icicle.importers",
  build(app) {
    app.add(ImporterKind, imageImporter);
  },
});
