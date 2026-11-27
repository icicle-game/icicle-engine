// Node builtins only at runtime: the engine's own resolve hooks load this before any engine module.
import { readdirSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import type { Optional } from "@icicle-engine/core";

/** The engine the Editor ships: the directory that holds `packages/<name>/`. */
export const engineRoot: URL = new URL("../../../", import.meta.url);

/**
 * The file `@icicle-engine/<name>[/<subpath>]` loads, by that package's own `exports` in the engine
 * at `root`; undefined for any other specifier. Throws for a package or subpath the engine lacks,
 * and for an `exports` entry that is not a plain string.
 */
export function engineModule(
  specifier: string,
  root: URL = engineRoot,
  read: (file: URL) => string = (file) => readFileSync(file, "utf8"),
): Optional<URL> {
  const match = /^@icicle-engine\/([^/]+)(\/.*)?$/.exec(specifier);
  if (!match) return undefined;
  const [, name, subpath = ""] = match;
  const dir = new URL(`packages/${name}/`, root);
  let exports: Optional<Record<string, unknown>>;
  try {
    ({ exports } = JSON.parse(read(new URL("package.json", dir))));
  } catch (cause) {
    throw new Error(`The Bundled Engine has no package for ${specifier}.`, { cause });
  }
  const target = exports?.[`.${subpath}`];
  if (typeof target !== "string") {
    throw new Error(`The Bundled Engine's package exports no plain file for ${specifier}.`);
  }
  return new URL(target, dir);
}

/**
 * The tsconfig a Project's own extends to type its Game against the engine at `root`: the engine's
 * compiler options, and every export of every package in it (`names`, its `packages/` directories)
 * by path, the files `engineModule` loads.
 */
export function engineTsconfig(
  root: URL = engineRoot,
  read: (file: URL) => string = (file) => readFileSync(file, "utf8"),
  names: string[] = readdirSync(new URL("packages/", root)),
): string {
  // A drive-letter root is a Windows path wherever this runs; tsconfig takes forward slashes there.
  const windows = /^\/[A-Za-z]:\//.test(root.pathname);
  const path = (url: URL) => fileURLToPath(url, { windows }).replaceAll("\\", "/");
  const paths: Record<string, string[]> = {};
  for (const name of names) {
    const dir = new URL(`packages/${name}/`, root);
    const { exports = {} } = JSON.parse(read(new URL("package.json", dir)));
    for (const [subpath, target] of Object.entries(exports)) {
      if (typeof target !== "string") continue;
      paths[`@icicle-engine/${name}${subpath.slice(1)}`] = [path(new URL(target, dir))];
    }
  }
  const { compilerOptions: base = {} } = JSON.parse(read(new URL("tsconfig.base.json", root))) as {
    compilerOptions?: Record<string, unknown>;
  };
  // Inlined rather than `extends`: an absolute drive-letter `extends` fails Vite's OXC resolver on Windows.
  const tsconfig = {
    compilerOptions: {
      ...base,
      // The engine's options are for its own build, which writes files; a Project only checks its
      // Game, and `tsc -p` there must leave nothing next to the engine's sources.
      composite: false,
      emitDeclarationOnly: false,
      isolatedDeclarations: false,
      noEmit: true,
      types: [path(new URL("node_modules/@webgpu/types", root))],
      paths,
    },
  };
  return `${JSON.stringify(tsconfig, null, 2)}\n`;
}
