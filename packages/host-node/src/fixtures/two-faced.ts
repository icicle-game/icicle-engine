import { isMainThread } from "node:worker_threads";
import { definePlugin, type Plugin, system, Update } from "@icicle-engine/core";

/** Registers an extra System on the main thread only, which a `build` must never do. */
export const TwoFacedPlugin: Plugin = definePlugin({
  name: "twofaced",
  build(app) {
    if (isMainThread) app.addSystems(Update, [system("twofaced.extra", {}, () => {})]);
  },
});
