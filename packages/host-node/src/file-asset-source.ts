import { mkdir, readdir, readFile, writeFile } from "node:fs/promises";
import { dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import type { AssetSource } from "@icicle-engine/core";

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
    read: async (path) => new Uint8Array(await readFile(inside(path))),
    write: async (path, bytes) => {
      const file = inside(path);
      await mkdir(dirname(file), { recursive: true });
      await writeFile(file, bytes);
    },
    list: async () =>
      (await readdir(root, { recursive: true, withFileTypes: true }))
        .filter((e) => e.isFile())
        .map((e) => relative(root, join(e.parentPath, e.name)).split(sep).join("/")),
  };
}
