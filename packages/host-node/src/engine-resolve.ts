// Node builtins only at runtime: the engine's own resolve hooks load this before any engine module.
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

/** The engine root directory that holds `packages/<name>/`. */
export const engineRoot: URL = new URL("../../../", import.meta.url);

/** One `@icicle-engine/*` package export discovered from the Bundled Engine's `packages/` tree. */
export interface BundledEngineExport {
  readonly specifier: string;
  readonly target: URL;
  readonly path: string;
}

/**
 * Discovers every plain-string export of every `@icicle-engine/*` package under `root/packages/`,
 * ordered longest specifier first so prefix matchers resolve subpaths before package roots.
 * Returns `[]` when `packages/` does not exist (such as inside a compiled executable's `$bunfs`).
 */
export function bundledEngineExports(
  root: URL = engineRoot,
  options: {
    readonly read?: (file: URL) => string;
    readonly names?: readonly string[];
  } = {},
): BundledEngineExport[] {
  const read = options.read ?? ((file: URL) => readFileSync(file, "utf8"));
  const packagesDir = new URL("packages/", root);
  let names: readonly string[];
  if (options.names !== undefined) {
    names = options.names;
  } else {
    if (!existsSync(packagesDir)) return [];
    names = readdirSync(packagesDir);
  }
  // A drive-letter root is a Windows path wherever this runs.
  const windows = /^\/[A-Za-z]:\//.test(root.pathname);
  const exportsList: BundledEngineExport[] = [];
  for (const name of names) {
    const dir = new URL(`${name}/`, packagesDir);
    let pkg: { exports?: Record<string, unknown> };
    try {
      pkg = JSON.parse(read(new URL("package.json", dir)));
    } catch {
      continue;
    }
    for (const [subpath, target] of Object.entries(pkg.exports ?? {})) {
      if (typeof target !== "string") continue;
      const targetUrl = new URL(target, dir);
      exportsList.push({
        specifier: `@icicle-engine/${name}${subpath.slice(1)}`,
        target: targetUrl,
        path: fileURLToPath(targetUrl, { windows }),
      });
    }
  }
  exportsList.sort(
    (a, b) => b.specifier.length - a.specifier.length || a.specifier.localeCompare(b.specifier),
  );
  return exportsList;
}

/**
 * The tsconfig a Project's own extends to type its Game against the engine at `root`: the engine's
 * compiler options, and every export of every package in it (`names`, its `packages/` directories)
 * by path.
 */
export function engineTsconfig(
  root: URL = engineRoot,
  read: (file: URL) => string = (file) => readFileSync(file, "utf8"),
  names?: readonly string[],
): string {
  // A drive-letter root is a Windows path wherever this runs; tsconfig takes forward slashes there.
  const windows = /^\/[A-Za-z]:\//.test(root.pathname);
  const toSlashPath = (url: URL) => fileURLToPath(url, { windows }).replaceAll("\\", "/");
  const paths: Record<string, string[]> = {};
  for (const entry of bundledEngineExports(root, { read, ...(names !== undefined && { names }) })) {
    paths[entry.specifier] = [entry.path.replaceAll("\\", "/")];
  }
  const { compilerOptions: base = {} } = JSON.parse(read(new URL("tsconfig.base.json", root))) as {
    compilerOptions?: Record<string, unknown>;
  };
  // Inlined rather than `extends`: an absolute drive-letter `extends` fails Vite's OXC resolver on Windows.
  const tsconfig = {
    compilerOptions: {
      ...base,
      composite: false,
      emitDeclarationOnly: false,
      isolatedDeclarations: false,
      noEmit: true,
      types: [toSlashPath(new URL("node_modules/@webgpu/types", root))],
      paths,
    },
  };
  return `${JSON.stringify(tsconfig, null, 2)}\n`;
}
