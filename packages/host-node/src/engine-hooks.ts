// Resolves every `@icicle-engine/*` import, and require, to the Bundled Engine, whatever the
// importer's own node_modules hold. Load it before any engine module: first import of an entry
// module, or `node --import` (which worker_threads inherit).
import { registerHooks } from "node:module";
import { engineModule } from "./engine-resolve.ts";
import "./game-revision.ts";

registerHooks({
  resolve(specifier, context, nextResolve) {
    const url = engineModule(specifier);
    return url ? { url: url.href, shortCircuit: true } : nextResolve(specifier, context);
  },
});
