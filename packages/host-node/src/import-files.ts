import { constants } from "node:fs";
import { copyFile, mkdir } from "node:fs/promises";
import { basename, isAbsolute, join, posix } from "node:path";
import {
  type AssetClaimant,
  type InspectionMethods,
  invalidParams,
  isPassedOver,
  splitEnding,
} from "@icicle-engine/core";
import { rootFs } from "@icicle-engine/node-io";

type ImportFiles = InspectionMethods["host.import_files"];

/**
 * Copies each file at an absolute path into `folder` of the Project at `root`, one of its directories
 * `dirs` or below one, as `host.import_files` does: a name already taken becomes name-2, name-3 and so on, before the ending one of `claimants` claims.
 */
export async function importFiles(
  root: string,
  dirs: readonly string[],
  { paths, folder }: ImportFiles["params"],
  claimants: readonly AssetClaimant[] = [],
): Promise<ImportFiles["result"]> {
  const within = posix.normalize(folder.replaceAll("\\", "/")).replace(/\/$/, "");
  if (!dirs.some((d) => within === d || within.startsWith(`${d}/`))) {
    const names = dirs.map((d) => `"${d}"`).join(" or ");
    throw invalidParams("folder", `must be ${names} or a directory in it, not "${folder}"`);
  }
  if (within.split("/").some(isPassedOver)) {
    throw invalidParams("folder", "is in a dot directory or node_modules, where no Asset is found");
  }
  const own = dirs.find((d) => within.startsWith(`${d}/`));
  const dir =
    own === undefined
      ? join(root, within)
      : await rootFs(join(root, own), { label: "Project" })
          .inside(within.slice(own.length + 1))
          .catch((e: Error) => {
            throw invalidParams("folder", `cannot be imported into: ${e.message.slice(0, -1)}`);
          });
  const result: ImportFiles["result"] = { imported: [], failed: [] };
  for (const source of paths) {
    if (!isAbsolute(source)) {
      result.failed.push({ source, error: `"${source}" is not an absolute path.` });
      continue;
    }
    await mkdir(dir, { recursive: true });
    const [stem, ext] = splitEnding(claimants, basename(source));
    for (let n = 1; ; n++) {
      const name = n === 1 ? `${stem}${ext}` : `${stem}-${n}${ext}`;
      try {
        await copyFile(source, join(dir, name), constants.COPYFILE_EXCL);
        result.imported.push({ source, path: `${within}/${name}` });
        break;
      } catch (e) {
        if ((e as NodeJS.ErrnoException).code === "EEXIST") continue;
        result.failed.push({ source, error: (e as Error).message });
        break;
      }
    }
  }
  return result;
}
