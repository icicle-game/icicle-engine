import { defineConfig, type UserConfig } from "vite";

// Cross-origin isolation unlocks SharedArrayBuffer for the worker paths.
const isolation = {
  "Cross-Origin-Opener-Policy": "same-origin",
  "Cross-Origin-Embedder-Policy": "require-corp",
};

const config: UserConfig = defineConfig({
  server: { headers: isolation, forwardConsole: true },
  preview: { headers: isolation },
});

export default config;
