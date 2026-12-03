import { mkdir, readFile, writeFile } from "node:fs/promises";
import { dirname, join } from "node:path";
import { engineTsconfig } from "@icicle-engine/host-node";

/**
 * Writes the `.icicle/tsconfig.json` the Project's own `tsconfig.json` extends, which types its Game
 * against this engine, unless the same text is there; a failure only warns, as typing is no reason
 * to keep a Project from opening.
 */
export async function writeProjectTsconfig(root: string): Promise<void> {
  const file = join(root, ".icicle", "tsconfig.json");
  try {
    const tsconfig = engineTsconfig();
    if ((await readFile(file, "utf8").catch(() => undefined)) === tsconfig) return;
    await mkdir(dirname(file), { recursive: true });
    await writeFile(file, tsconfig);
  } catch (e) {
    console.warn(`Could not write ${file}: ${(e as Error).message}`);
  }
}
