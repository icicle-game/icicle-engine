// Resolves every `@icicle-engine/*` import, and require, to the Bundled Engine, whatever the
// importer's own node_modules hold. Load it before any engine module: first import of an entry
// module, or `bun --preload` (and imported by worker entries).
import { createRequire } from "node:module";
import { bundledEngineExports } from "./engine-resolve.ts";
import "./game-revision.ts";

const installedKey = Symbol.for("icicle.engineHooksInstalled");
const g = globalThis as Record<symbol, boolean>;

if (!g[installedKey] && typeof Bun !== "undefined" && typeof Bun.plugin === "function") {
  g[installedKey] = true;
  const exportsList = bundledEngineExports();
  if (exportsList.length > 0) {
    const req = createRequire(import.meta.url);
    Bun.plugin({
      name: "icicle-bundled-engine",
      setup(build) {
        for (const { specifier, path } of exportsList) {
          build.module(specifier, () => ({
            exports: req(path),
            loader: "object",
          }));
        }
      },
    });
  }
}
