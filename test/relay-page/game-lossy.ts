import { defineMethod, definePlugin, type Plugin, schema } from "@icicle-engine/core";
import { Renderer } from "@icicle-engine/render";
import render from "./game-render.ts";

/** The orange half of `game-render`, and a method that destroys the GPU device it renders with. */
const game: Plugin = definePlugin({
  name: "lossy",
  requires: [render],
  register: [
    defineMethod({
      id: "lossy.destroy_device",
      summary: "Destroys the GPU device the render side runs on.",
      effect: "control",
      params: schema.empty(),
      result: schema.empty(),
      handle(_, app) {
        (app.world.resource(Renderer) as Renderer).session.device.destroy();
        return {};
      },
    }),
  ],
});
export default game;
