import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { defineConfig } from "vite";

const benchDir = dirname(fileURLToPath(import.meta.url));
const repoRoot = resolve(benchDir, "..");

export default defineConfig({
  resolve: {
    alias: [
      {
        find: "@icicle-engine/types",
        replacement: resolve(repoRoot, "packages/types/src/index.ts"),
      },
      {
        find: "@icicle-engine/core/protocol-client",
        replacement: resolve(repoRoot, "packages/core/src/protocol-client.ts"),
      },
      {
        find: "@icicle-engine/core",
        replacement: resolve(repoRoot, "packages/core/src/index.ts"),
      },
      {
        find: "@icicle-engine/gpu",
        replacement: resolve(repoRoot, "packages/gpu/src/index.ts"),
      },
      {
        find: "@icicle-engine/render",
        replacement: resolve(repoRoot, "packages/render/src/index.ts"),
      },
      {
        find: "@icicle-engine/host-browser",
        replacement: resolve(repoRoot, "packages/host-browser/src/index.ts"),
      },
      {
        find: "wesl",
        replacement: resolve(repoRoot, "packages/render/node_modules/wesl/dist/index.js"),
      },
    ],
  },
  server: {
    fs: {
      allow: [benchDir, repoRoot],
    },
  },
  optimizeDeps: {
    exclude: [
      "@icicle-engine/core",
      "@icicle-engine/gpu",
      "@icicle-engine/render",
      "@icicle-engine/host-browser",
      "@icicle-engine/types",
    ],
  },
});
