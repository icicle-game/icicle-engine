import { randomUUID } from "node:crypto";
import { mkdir, readdir, readFile, rename, rm, writeFile } from "node:fs/promises";
import { dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import {
  type AddressedPlugin,
  type AssetSource,
  AssetSourceKind,
  definePlugin,
  type HostFiles,
  NotFoundError,
  type Plugin,
} from "@icicle-engine/core";

/** Serves the directory `root` as the Asset Source `icicle.files`. */
export const AssetDirectoryPlugin: Plugin<{ root: string }> = definePlugin({
  name: "icicle.files",
  defaults: { root: "." },
  build: (app, { root }) => void app.add(AssetSourceKind, fileAssetSource("icicle.files", root)),
});

/** AssetDirectoryPlugin over `root`, by address, so Task Pool Workers can import it again. */
export const assetDirectory = (root: string): AddressedPlugin => ({
  module: import.meta.url,
  export: "AssetDirectoryPlugin",
  config: { root },
  plugin: AssetDirectoryPlugin,
});

/**
 * Writes `file` whole or not at all, so writes of it at once never mix: a temporary file beside
 * it, then renamed over it.
 */
export async function writeWhole(file: string, bytes: Uint8Array): Promise<void> {
  const temp = `${file}.${randomUUID()}.tmp`;
  try {
    await writeFile(temp, bytes);
    await rename(temp, file);
  } catch (e) {
    await rm(temp, { force: true });
    throw e;
  }
}

/** An Asset Source over a directory, mounted at the root; it reads and writes only inside `root`. */
export function fileAssetSource(id: string, root: string): AssetSource {
  // shortcut: the check is on the path text, so a symlink inside the root can still lead out of it; resolve real paths if roots ever hold untrusted links.
  const inside = (path: string): string => {
    const file = resolve(root, path);
    const rel = relative(root, file);
    if (rel === "" || rel.split(sep)[0] === ".." || isAbsolute(rel)) {
      throw new RangeError(`"${path}" is outside the Asset Source root.`);
    }
    return file;
  };
  return {
    id,
    prefix: "",
    read: async (path) =>
      new Uint8Array(
        await readFile(inside(path)).catch((e: NodeJS.ErrnoException) => {
          throw e.code === "ENOENT" ? new NotFoundError(`No file "${path}".`, { cause: e }) : e;
        }),
      ),
    write: async (path, bytes) => {
      const file = inside(path);
      await mkdir(dirname(file), { recursive: true });
      await writeWhole(file, bytes);
    },
    list: async () =>
      (await readdir(root, { recursive: true, withFileTypes: true }))
        .filter((e) => e.isFile())
        .map((e) => relative(root, join(e.parentPath, e.name)).split(sep).join("/")),
  };
}

/** Host IO over the directory `root`: the files under it, which a path cannot leave. */
export function nodeFiles(root: string): HostFiles {
  const files = fileAssetSource("icicle.project", root);
  return {
    read: files.read,
    write: files.write as HostFiles["write"],
    async list(dir) {
      if (dir.split(/[\\/]/).includes("..") || isAbsolute(dir)) {
        throw new RangeError(`"${dir}" is outside the Project root.`);
      }
      const listed = fileAssetSource("icicle.project", join(root, dir)).list;
      return (await listed?.().catch((e: NodeJS.ErrnoException) => {
        if (e.code === "ENOENT") return [];
        throw e;
      })) as string[];
    },
  };
}
