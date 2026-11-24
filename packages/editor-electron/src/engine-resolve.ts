// Node builtins only: the engine's own resolve hooks load this before any engine module.
import { readFileSync } from "node:fs";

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
): URL | undefined {
  const match = /^@icicle-engine\/([^/]+)(\/.*)?$/.exec(specifier);
  if (!match) return undefined;
  const [, name, subpath = ""] = match;
  const dir = new URL(`packages/${name}/`, root);
  let exports: Record<string, unknown> | undefined;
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
