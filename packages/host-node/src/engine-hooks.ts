// Resolves every `@icicle-engine/*` import, and require, to the Bundled Engine, whatever the
// importer's own node_modules hold. Load it before any engine module: first import of an entry
// module, or `bun --preload` (and imported by worker entries).
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { fileURLToPath } from "node:url";
import { engineRoot } from "./engine-resolve.ts";
import "./game-revision.ts";

const installedKey = Symbol.for("icicle.engineHooksInstalled");
const g = globalThis as Record<symbol, boolean>;

if (!g[installedKey] && typeof Bun !== "undefined" && typeof Bun.plugin === "function") {
  g[installedKey] = true;
  const req = createRequire(import.meta.url);
  const packagesDir = new URL("packages/", engineRoot);
  if (existsSync(packagesDir)) {
    const specifiers: Array<readonly [string, string]> = [];
    for (const name of readdirSync(packagesDir)) {
      const dir = new URL(`${name}/`, packagesDir);
      let pkgJson: { exports?: Record<string, unknown> };
      try {
        pkgJson = JSON.parse(readFileSync(new URL("package.json", dir), "utf8"));
      } catch {
        continue;
      }
      for (const [subpath, target] of Object.entries(pkgJson.exports ?? {})) {
        if (typeof target !== "string") continue;
        const spec = `@icicle-engine/${name}${subpath.slice(1)}`;
        specifiers.push([spec, fileURLToPath(new URL(target, dir))]);
      }
    }
    Bun.plugin({
      name: "icicle-bundled-engine",
      setup(build) {
        for (const [spec, targetPath] of specifiers) {
          build.module(spec, () => ({
            exports: req(targetPath),
            loader: "object",
          }));
        }
      },
    });
  }
}
