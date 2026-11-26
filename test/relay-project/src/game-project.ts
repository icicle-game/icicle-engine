import {
  definePlugin,
  InspectionMethodKind,
  inspectionMethod,
  type Plugin,
  schema,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { CameraPlugin, RenderAssetsPlugin } from "@icicle-engine/render";
import { version } from "./version.ts";

/**
 * A Project's Game with Cameras and the engine's Importers, whose method reports the version its
 * code had when the App was built.
 */
const game: Plugin = definePlugin({
  name: "fixture",
  requires: [CameraPlugin, RenderAssetsPlugin, ImportersPlugin],
  build: (app) =>
    void app.add(
      InspectionMethodKind,
      inspectionMethod({
        id: "fixture.version",
        summary: "Reports the Game code's version.",
        effect: "read",
        params: schema.object({}),
        result: schema.number(),
        handle: () => version,
      }),
    ),
});
export default game;
