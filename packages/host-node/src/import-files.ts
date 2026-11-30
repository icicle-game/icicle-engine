import { constants } from "node:fs";
import { copyFile, mkdir } from "node:fs/promises";
import { basename, extname, isAbsolute, join, posix } from "node:path";
import { IcicleError, type InspectionMethods } from "@icicle-engine/core";

type ImportFiles = InspectionMethods["host.import_files"];

/**
 * Copies each file at an absolute path into `folder` of `assetRoot`, as `host.import_files` does:
 * a name already taken becomes name-2, name-3 and so on.
 */
export async function importFiles(
  assetRoot: string,
  { paths, folder }: ImportFiles["params"],
): Promise<ImportFiles["result"]> {
  const within = posix.normalize(folder.replaceAll("\\", "/"));
  if (isAbsolute(folder) || posix.isAbsolute(within) || within.split("/")[0] === "..") {
    throw new IcicleError(
      "icicle.invalid_params",
      `Invalid params: "folder" must be a path inside the asset root, not "${folder}".`,
      { path: "folder" },
    );
  }
  const prefix = within === "." ? "" : `${within}/`;
  const dir = join(assetRoot, within);
  const result: ImportFiles["result"] = { imported: [], failed: [] };
  for (const source of paths) {
    if (!isAbsolute(source)) {
      result.failed.push({ source, error: `"${source}" is not an absolute path.` });
      continue;
    }
    await mkdir(dir, { recursive: true });
    const ext = extname(source);
    const stem = basename(source, ext);
    for (let n = 1; ; n++) {
      const name = n === 1 ? `${stem}${ext}` : `${stem}-${n}${ext}`;
      try {
        await copyFile(source, join(dir, name), constants.COPYFILE_EXCL);
        result.imported.push({ source, path: `${prefix}${name}` });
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
