// Node builtins only at runtime: engine-hooks loads this before any engine module.
import { type Stats, statSync } from "node:fs";
import { registerHooks } from "node:module";
import { resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import type { Optional } from "@icicle-engine/core";

const tag = "icicle-revision";
let revisions = 0;
/** What `filesOf` gives. */
const files = new Map<string, Map<string, string>>();

/** A number for a module path's next load, which no earlier load in this process had. */
export const nextRevision = (): number => ++revisions;

/** What tells one content of a file from another; the same for every file that is not there. */
export const stampOf = (file: Optional<Pick<Stats, "mtimeMs" | "size">>): string =>
  file ? `${file.mtimeMs}:${file.size}` : "none";

/**
 * The files load `revision` has asked for so far, by path, each with its stamp just before it was
 * read; packages left out, files that were not there included.
 */
export const filesOf = (revision: number): ReadonlyMap<string, string> =>
  files.get(String(revision)) ?? new Map<string, string>();

function asked(revision: string, path: string): void {
  const known = files.get(revision) ?? new Map<string, string>();
  files.set(revision, known);
  if (!known.has(path)) known.set(path, stampOf(statSync(path, { throwIfNoEntry: false })));
}

/**
 * The URL that imports the module at `path`. With a revision, it and every module it imports by a
 * path, directly or not, load from their files anew; packages stay the ones already loaded.
 */
export function moduleUrl(path: string, revision?: Optional<number>): string {
  const url = pathToFileURL(resolve(path));
  if (revision !== undefined) {
    url.searchParams.set(tag, String(revision));
    asked(String(revision), fileURLToPath(url));
  }
  return url.href;
}

// Passes the importer's revision on. shortcut: each revision stays in memory, and a CommonJS module
// keeps its first one, as Node caches it by file; run the Apps in a fresh thread if either hurts.
registerHooks({
  resolve(specifier, context, nextResolve) {
    const { parentURL } = context;
    // A package, such as the engine, is one instance for the whole process.
    const own = context.conditions.includes("import") && /^([./#]|file:)/.test(specifier);
    const revision = own && parentURL?.includes(tag) && new URL(parentURL).searchParams.get(tag);
    if (!revision) return nextResolve(specifier, context);
    try {
      const resolved = nextResolve(specifier, context);
      const url = new URL(resolved.url);
      if (url.protocol !== "file:" || url.pathname.includes("/node_modules/")) return resolved;
      asked(revision, fileURLToPath(url));
      url.searchParams.set(tag, revision);
      return { ...resolved, url: url.href };
    } catch (e) {
      if (!specifier.startsWith("#")) asked(revision, fileURLToPath(new URL(specifier, parentURL)));
      throw e;
    }
  },
});
