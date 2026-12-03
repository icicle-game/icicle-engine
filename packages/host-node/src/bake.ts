import "./engine-hooks.ts";
import { createHash } from "node:crypto";
import { readFile, rm } from "node:fs/promises";
import { join } from "node:path";
import {
  type AssetManifest,
  type AssetStore,
  AssetsResource,
  authoredKindOf,
  type BrokenAssetRef,
  brokenAssetRefs,
  createApp,
  IcicleError,
  isSidecar,
  parseAssetManifest,
  projectDirs,
} from "@icicle-engine/core";
import { writeWhole } from "@icicle-engine/node-io";
import { assetDirectories, ownFile, projectMounts } from "./file-asset-source.ts";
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
 * and checks its references as asset.broken_refs does. Then writes the Baked Data of every file of
 * its assets, and of each in the directory of its code that is an Asset, to
 * `<out>/baked/<content hash>.bin`: each Asset an Importer makes of it, through the Import Cache, or
 * else the file as it is, Import Settings and code left out. Last comes the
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
  const baked = join(out, "baked");
  const manifestFile = join(baked, "manifest.json");
  // A manifest left from an earlier bake would describe files this one may not write; only what
  // vite build wrote of the Game stays.
  const game = await readFile(manifestFile, "utf8").then(
    (text) => {
      try {
        return parseAssetManifest(text).game;
      } catch {
        return undefined;
      }
    },
    () => undefined,
  );
  const unbaked = {
    format: "icicle.assetManifest@1",
    ...(game !== undefined && { game }),
  } as const;
  const writeManifest = (manifest: AssetManifest) =>
    writeWhole(manifestFile, new TextEncoder().encode(`${JSON.stringify(manifest, null, 2)}\n`));
  if (game === undefined) await rm(manifestFile, { force: true });
  else await writeManifest({ ...unbaked, assets: {}, ids: {} });
  const app = createApp({
    plugins: [
      assetDirectories(projectMounts(root, projectManifest)),
      await loadGame(join(root, await project.game())),
    ],
    host: nodeHost({ root }),
  });
  try {
    const broken = (await brokenAssetRefs(app)).filter((b) => ownFile(projectManifest)(b.file));
    if (broken.length > 0) {
      return { problems: broken.map(brokenRefText), assets: 0 };
    }
    const store = app.world.resource(AssetsResource) as AssetStore;
    const [assets, code] = projectDirs(projectManifest);
    // Beside code lie files no Asset is made of, such as a tsconfig.
    const files = [
      ...(await store.list(`${assets}/`)),
      ...(await store.list(`${code}/`)).filter(store.takesId),
    ];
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
    // What bundles the Game's code takes the code in.
    const isBaked = (file: string) => !isSidecar(file) && !authoredKindOf(app.registry, file)?.code;
    for (const file of files.filter(isBaked)) {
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
      ...unbaked,
      assets: sorted,
      ids,
      ...(Object.keys(sortedChunks).length > 0 && { chunks: sortedChunks }),
    };
    await writeManifest(manifest);
    return { problems: [], assets: Object.keys(sorted).length };
  } finally {
    await app.dispose();
  }
}
