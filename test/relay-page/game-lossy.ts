import {
  definePlugin,
  InspectionMethodKind,
  inspectionMethod,
  type Plugin,
  schema,
} from "@icicle-engine/core";
import { Renderer } from "@icicle-engine/render";
import render from "./game-render.ts";

/** The orange half of `game-render`, and a method that destroys the GPU device it renders with. */
const game: Plugin = definePlugin({
  name: "lossy",
  requires: [render],
  build: (app) =>
    void app.add(
      InspectionMethodKind,
      inspectionMethod({
        id: "lossy.destroy_device",
        summary: "Destroys the GPU device the render side runs on.",
        effect: "control",
        params: schema.object({}),
        result: schema.object({}),
        handle(_, app) {
          (app.world.resource(Renderer) as Renderer).session.device.destroy();
          return {};
        },
      }),
    ),
});
export default game;
