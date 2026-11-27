import { isMainThread } from "node:worker_threads";
import { definePlugin, defineSystem, type Plugin, Update } from "@icicle-engine/core";

/** Registers an extra System on the main thread only, which a `build` must never do. */
export const TwoFacedPlugin: Plugin = definePlugin({
  name: "twofaced",
  register: () => [isMainThread && defineSystem({ id: "twofaced.extra", on: Update, run() {} })],
});
