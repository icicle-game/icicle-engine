// Node builtins only at runtime: engine-hooks loads this before any engine module.
import { registerHooks } from "node:module";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import type { Optional } from "@icicle-engine/core";

const tag = "icicle-revision";
let revisions = 0;

/** A number for a module path's next load, which no earlier load in this process had. */
export const nextRevision = (): number => ++revisions;

/**
 * The URL that imports the module at `path`. With a revision, it and every module it imports by a
 * path, directly or not, load from their files anew; packages stay the ones already loaded.
 */
export function moduleUrl(path: string, revision?: Optional<number>): string {
  const url = pathToFileURL(resolve(path));
  if (revision !== undefined) url.searchParams.set(tag, String(revision));
  return url.href;
}

// Passes the importer's revision on. shortcut: each revision stays in memory, and a CommonJS module
// keeps its first one, as Node caches it by file; run the Apps in a fresh thread if either hurts.
registerHooks({
  resolve(specifier, context, nextResolve) {
    const resolved = nextResolve(specifier, context);
    if (!context.parentURL?.includes(tag) || !context.conditions.includes("import"))
      return resolved;
    // A package, such as the engine, is one instance for the whole process.
    if (!/^([./#]|file:)/.test(specifier)) return resolved;
    const revision = new URL(context.parentURL).searchParams.get(tag);
    const url = new URL(resolved.url);
    if (!revision || url.protocol !== "file:" || url.pathname.includes("/node_modules/")) {
      return resolved;
    }
    url.searchParams.set(tag, revision);
    return { ...resolved, url: url.href };
  },
});
