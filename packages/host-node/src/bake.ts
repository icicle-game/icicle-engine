import { createHash } from "node:crypto";
import { mkdir, rm } from "node:fs/promises";
import { join } from "node:path";
import {
  type AssetManifest,
  type AssetStore,
  AssetsResource,
  createApp,
  createInspectionClient,
  IcicleError,
  InspectionPlugin,
  importSettingsSuffix,
  serveInspection,
} from "@icicle-engine/core";
import { assetDirectory, fileAssetSource, writeWhole } from "./file-asset-source.ts";
import { loadGame, openProject } from "./headless.ts";
import { nodeHost } from "./node-host.ts";

export interface BakeResult {
  /** The broken references, or else the imports that failed; with any, no Asset Manifest was written. */
  readonly problems: readonly string[];
  /** The Assets the Asset Manifest lists. */
  readonly assets: number;
}

const reasons = {
  missing_file: "names a missing file",
  missing_asset: "names an Asset its file does not make",
  unknown_kind: "names no registered Asset Kind",
} as const;

/**
 * Bakes the Project at `dir` for release. Builds its App without starting it, so no GPU is needed,
 * and checks its references as asset.broken_refs does. Then writes the Baked Data of every file
 * under the asset root to `<out>/baked/<content hash>.bin`: each Asset an Importer makes of it,
 * through the Import Cache, or else the file as it is, Import Settings left out. Last comes the
 * Asset Manifest, `<out>/baked/manifest.json`, which a problem leaves unwritten.
 */
export async function bake(
  dir: string,
  { out = join(dir, "dist") }: { readonly out?: string } = {},
): Promise<BakeResult> {
  const project = await openProject(dir);
  if (!project)
    throw new IcicleError("icicle.invalid_input", `"${dir}" is not a Project directory.`);
  const { root, manifest: projectManifest } = project;
  const assets = join(root, projectManifest.assets);
  const baked = join(out, "baked");
  const manifestFile = join(baked, "manifest.json");
  // A manifest left from an earlier bake would describe files this one may not write.
  await rm(manifestFile, { force: true });
  const app = createApp({
    plugins: [
      InspectionPlugin,
      assetDirectory(assets),
      await loadGame(join(root, projectManifest.game)),
    ],
    host: nodeHost({ root }),
  });
  try {
    const client = createInspectionClient(serveInspection(app));
    const { broken } = await client.call("asset.broken_refs", {});
    if (broken.length > 0) {
      const problems = broken.map((b) => `${b.file}: "${b.ref}" ${reasons[b.reason]}.`);
      return { problems, assets: 0 };
    }
    const store = app.world.resource(AssetsResource) as AssetStore;
    const files = (await (fileAssetSource("icicle.files", assets).list?.() ?? [])).sort();
    const written: Record<string, string> = {};
    const problems: string[] = [];
    await mkdir(baked, { recursive: true });
    const put = async (path: string, bytes: Uint8Array) => {
      const name = `${createHash("sha256").update(bytes).digest("hex").slice(0, 32)}.bin`;
      written[path] = name;
      await writeWhole(join(baked, name), bytes);
    };
    for (const file of files.filter((f) => !f.endsWith(importSettingsSuffix))) {
      const imported = await store.importFile(file);
      if (!imported) await put(file, await store.read(file));
      else if (!imported.result) problems.push(`"${file}" failed to import: ${imported.error}`);
      else {
        for (const [name, bytes] of Object.entries(imported.result.assets))
          await put(name === "" ? file : `${file}#${name}`, bytes);
      }
    }
    if (problems.length > 0) return { problems, assets: 0 };
    const sorted = Object.fromEntries(Object.entries(written).sort(([a], [b]) => (a < b ? -1 : 1)));
    const manifest: AssetManifest = { format: "icicle.assetManifest@1", assets: sorted };
    await writeWhole(
      manifestFile,
      new TextEncoder().encode(`${JSON.stringify(manifest, null, 2)}\n`),
    );
    return { problems: [], assets: Object.keys(sorted).length };
  } finally {
    await app.dispose();
  }
}
