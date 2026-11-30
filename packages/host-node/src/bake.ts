import { createHash } from "node:crypto";
import { rm } from "node:fs/promises";
import { join } from "node:path";
import {
  type AssetManifest,
  type AssetStore,
  AssetsResource,
  type BrokenAssetRef,
  brokenAssetRefs,
  createApp,
  IcicleError,
  importSettingsSuffix,
} from "@icicle-engine/core";
import { writeWhole } from "@icicle-engine/node-io";
import { assetDirectory, fileAssetSource } from "./file-asset-source.ts";
import { loadGame, openProject } from "./headless.ts";
import { nodeHost } from "./node-host.ts";

export interface BakeResult {
  /** The broken references, or else the imports that failed; with any, no Asset Manifest was written. */
  readonly problems: readonly string[];
  /** The Assets the Asset Manifest lists. */
  readonly assets: number;
}

const reasons: Record<BrokenAssetRef["reason"], string> = {
  unknown_kind: "names no registered Asset Kind",
  unknown_id: "names an Asset Id no file has",
  duplicate_id: "is an Asset Id several files have",
  path_ref: "names a file by its path",
  missing_file: "names a missing file",
  missing_asset: "names an Asset its file does not make",
  wrong_kind: "names an Asset of another kind",
};

/** A broken reference in a line: where it is, why it is broken, and what would mend it. */
export function brokenRefText(b: BrokenAssetRef): string {
  const at = b.line === undefined ? b.file : `${b.file}:${b.line}`;
  const path = b.path === undefined || b.ref.includes(b.path) ? "" : ` (${b.path})`;
  const others = b.candidates?.length ? `: ${b.candidates.join(", ")}` : "";
  const fix = b.fix === undefined ? "" : `; write "${b.fix}"`;
  return `${at}: "${b.ref}"${path} ${reasons[b.reason]}${others}${fix}.`;
}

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
  const project = await openProject(dir, { baked: false });
  if (!project)
    throw new IcicleError("icicle.invalid_input", `"${dir}" is not a Project directory.`);
  const { root, manifest: projectManifest } = project;
  const assets = join(root, projectManifest.assets);
  const baked = join(out, "baked");
  const manifestFile = join(baked, "manifest.json");
  // A manifest left from an earlier bake would describe files this one may not write.
  await rm(manifestFile, { force: true });
  const app = createApp({
    plugins: [assetDirectory(assets), await loadGame(join(root, projectManifest.game))],
    host: nodeHost({ root }),
  });
  try {
    const broken = await brokenAssetRefs(app);
    if (broken.length > 0) {
      return { problems: broken.map(brokenRefText), assets: 0 };
    }
    const store = app.world.resource(AssetsResource) as AssetStore;
    const files = (await fileAssetSource("icicle.files", assets).list?.()) ?? [];
    const written: Record<string, string> = {};
    const writtenChunks: Record<string, string> = {};
    const problems: string[] = [];
    const writeHashed = async (bytes: Uint8Array): Promise<string> => {
      const name = `${createHash("sha256").update(bytes).digest("hex").slice(0, 32)}.bin`;
      await writeWhole(join(baked, name), bytes);
      return name;
    };
    const put = async (path: string, bytes: Uint8Array) => {
      written[path] = await writeHashed(bytes);
    };
    for (const file of files.filter((f) => !f.endsWith(importSettingsSuffix))) {
      const imported = await store.importFile(file);
      if (!imported) await put(file, await store.read(file));
      else if (!imported.result) problems.push(`"${file}" failed to import: ${imported.error}`);
      else {
        for (const [name, bytes] of Object.entries(imported.result.assets))
          await put(name === "" ? file : `${file}#${name}`, bytes);
        const chunkIds =
          imported.result.chunkIds ??
          (imported.result.chunks ? Object.keys(imported.result.chunks) : []);
        for (const chunkId of chunkIds) {
          const bytes = imported.result.chunks?.[chunkId] ?? (await imported.readChunk?.(chunkId));
          if (!bytes) {
            problems.push(`"${file}" is missing emitted chunk "${chunkId}".`);
            continue;
          }
          writtenChunks[`${file}#${chunkId}`] = await writeHashed(bytes);
        }
      }
    }
    if (problems.length > 0) return { problems, assets: 0 };
    const packed = [...new Set(Object.keys(written).map((p) => p.split("#", 1)[0] as string))];
    const ids = Object.fromEntries(
      packed.sort().flatMap((file) => {
        const id = store.ids.idOf(file);
        return id === undefined ? [] : [[file, id]];
      }),
    );
    const sorted = Object.fromEntries(Object.entries(written).sort(([a], [b]) => (a < b ? -1 : 1)));
    const sortedChunks = Object.fromEntries(
      Object.entries(writtenChunks).sort(([a], [b]) => (a < b ? -1 : 1)),
    );
    const manifest: AssetManifest = {
      format: "icicle.assetManifest@1",
      assets: sorted,
      ids,
      ...(Object.keys(sortedChunks).length > 0 && { chunks: sortedChunks }),
    };
    await writeWhole(
      manifestFile,
      new TextEncoder().encode(`${JSON.stringify(manifest, null, 2)}\n`),
    );
    return { problems: [], assets: Object.keys(sorted).length };
  } finally {
    await app.dispose();
  }
}
