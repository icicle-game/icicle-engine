import { definePlugin, type Plugin } from "@icicle-engine/core";

/** A Game whose start never ends: an error it does not catch stops the App Worker first. */
const game: Plugin = definePlugin({
  name: "uncaught",
  build() {},
  start: () =>
    new Promise<void>(() => {
      setTimeout(() => {
        throw new Error("thrown outside the start");
      });
    }),
});
export default game;
