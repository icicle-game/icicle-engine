import { readdir, readFile } from "node:fs/promises";
import { join, relative, sep } from "node:path";

/** Every file under `dir`, by its path relative to it (with `/`), with its bytes. */
export async function tree(dir: string): Promise<Record<string, Buffer>> {
  const files = (await readdir(dir, { recursive: true, withFileTypes: true })).filter((f) =>
    f.isFile(),
  );
  const entries = await Promise.all(
    files.map(async (f) => {
      const path = join(f.parentPath, f.name);
      return [relative(dir, path).split(sep).join("/"), await readFile(path)] as const;
    }),
  );
  return Object.fromEntries(entries);
}
