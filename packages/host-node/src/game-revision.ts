// Runtime builtins only: engine-hooks loads this before any engine module.
import { existsSync, readFileSync, type Stats, statSync } from "node:fs";
import { dirname, extname, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import type { Optional } from "@icicle-engine/core";

const scheme = "icicle-rev:";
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
  const abs = resolve(path);
  if (revision !== undefined) {
    asked(String(revision), abs);
    return `${scheme}${revision}:${abs}`;
  }
  return pathToFileURL(abs).href;
}

function resolveRelativeTarget(baseDir: string, specifier: string): string {
  if (specifier.startsWith("file:")) {
    return fileURLToPath(new URL(specifier));
  }
  const raw = resolve(baseDir, specifier);
  if (existsSync(raw)) return raw;
  for (const ext of [".ts", ".tsx", ".js", ".mjs", ".mts", ".json"]) {
    if (existsSync(raw + ext)) return raw + ext;
  }
  return raw;
}

function rewriteRevisionSpecifiers(source: string, filePath: string, revision: string): string {
  const baseDir = dirname(filePath);
  const rewriteSpec = (spec: string): string => {
    if (
      spec.startsWith("@icicle-engine/") ||
      spec.startsWith("node:") ||
      spec.startsWith("bun:") ||
      spec.startsWith(scheme)
    ) {
      return spec;
    }
    if (!/^([./]|file:)/.test(spec)) {
      try {
        return pathToFileURL(Bun.resolveSync(spec, baseDir)).href;
      } catch {
        return spec;
      }
    }
    const cleanSpec = spec.split("?")[0] ?? spec;
    const target = resolveRelativeTarget(baseDir, cleanSpec);
    if (target.includes("/node_modules/") || target.includes("\\node_modules\\")) {
      return pathToFileURL(target).href;
    }
    asked(revision, target);
    return `${scheme}${revision}:${target}`;
  };

  return source
    .replaceAll("import.meta.url", JSON.stringify(pathToFileURL(filePath).href))
    .replace(
      /(\b(?:from|import)\s*)(["'])([^"']+)\2(\s+with\s*\{\s*type\s*:\s*["']json["']\s*\})?/g,
      (_m, prefix: string, quote: string, spec: string, withClause?: string) => {
        const next = rewriteSpec(spec);
        // Custom namespace modules load JSON as JS default export without import attributes.
        const keepWith = next.startsWith(scheme) ? "" : (withClause ?? "");
        return `${prefix}${quote}${next}${quote}${keepWith}`;
      },
    )
    .replace(
      /(\bimport\s*\(\s*)(["'])([^"']+)\2/g,
      (_m, prefix: string, quote: string, spec: string) =>
        `${prefix}${quote}${rewriteSpec(spec)}${quote}`,
    );
}

const loaderForExt = (ext: string): "ts" | "tsx" | "js" | "jsx" | "json" => {
  switch (ext.toLowerCase()) {
    case ".tsx":
      return "tsx";
    case ".jsx":
      return "jsx";
    case ".js":
    case ".mjs":
    case ".cjs":
      return "js";
    case ".json":
      return "json";
    default:
      return "ts";
  }
};

const installedKey = Symbol.for("icicle.gameRevisionInstalled");
const g = globalThis as Record<symbol, boolean>;

if (!g[installedKey] && typeof Bun !== "undefined" && typeof Bun.plugin === "function") {
  g[installedKey] = true;
  Bun.plugin({
    name: "icicle-game-revision",
    setup(build) {
      build.onResolve({ filter: /^icicle-rev:/ }, (args) => ({
        path: args.path.slice(scheme.length),
        namespace: "icicle-rev",
      }));
      build.onLoad({ filter: /.*/, namespace: "icicle-rev" }, (args) => {
        const sep = args.path.indexOf(":");
        const revision = args.path.slice(0, sep);
        const filePath = args.path.slice(sep + 1);
        asked(revision, filePath);
        const text = readFileSync(filePath, "utf8");
        const loader = loaderForExt(extname(filePath));
        if (loader === "json") {
          return { contents: `export default ${text};`, loader: "js" };
        }
        return {
          contents: rewriteRevisionSpecifiers(text, filePath, revision),
          loader,
        };
      });
    },
  });
}
