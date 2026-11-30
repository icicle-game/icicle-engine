import { join } from "node:path";
import {
  type App,
  type AssetStore,
  AssetsResource,
  assignAssetIds,
  brokenAssetRefs,
  createApp,
  IcicleError,
} from "@icicle-engine/core";
import { brokenRefText } from "./bake.ts";
import { assetDirectories, ownFile, projectMounts } from "./file-asset-source.ts";
import { loadGame, openProject } from "./headless.ts";
import { nodeHost } from "./node-host.ts";

const storeOf = (app: App) => app.world.resource(AssetsResource) as AssetStore;

/**
 * Builds the App of the Project at `dir`, without starting it, for `use`, with whether a file is the
 * Project's own, not one the Game holds in memory; it knows where the last editing session saw each id.
 */
async function withProjectApp<T>(
  dir: string,
  use: (app: App, own: (path: string) => boolean) => Promise<T>,
): Promise<T> {
  const project = await openProject(dir, { baked: false });
  if (!project)
    throw new IcicleError("icicle.invalid_input", `"${dir}" is not a Project directory.`);
  const { root, manifest } = project;
  // Any copy of the Game has the Asset Kinds, and which of them keeps its id is settled here.
  const game = await project.game().catch((e: IcicleError) => {
    if (!e.candidates?.length) throw e;
    return e.candidates[0] as string;
  });
  const app = createApp({
    plugins: [assetDirectories(projectMounts(root, manifest)), await loadGame(join(root, game))],
    host: nodeHost({ root }),
  });
  try {
    await storeOf(app).recallIds();
    return await use(app, ownFile(manifest));
  } finally {
    await app.dispose();
  }
}

/** The Asset Id of each file of the Project at `dir` that has one, by its Asset Path, in order. */
export function listAssetIds(dir: string): Promise<(readonly [id: string, path: string])[]> {
  return withProjectApp(dir, async (app, own) => {
    const { ids, list } = storeOf(app);
    return (await list("")).filter(own).flatMap((path) => {
      const id = ids.idOf(path);
      return id === undefined ? [] : [[id, path] as const];
    });
  });
}

export interface ProjectIdsResult {
  /** What was changed, a line each. */
  readonly changes: readonly string[];
  /** What is left to settle, a line each. */
  readonly problems: readonly string[];
}

/**
 * Gives the files of the Project at `dir` that have no Asset Id one, and writes references by id
 * where its files refer by path. Of files that came with one id `fix` lets that with the shortest
 * path keep it.
 */
export function assignProjectIds(
  dir: string,
  { fix = false }: { readonly fix?: boolean } = {},
): Promise<ProjectIdsResult> {
  return withProjectApp(dir, async (app, own) => {
    const { assigned, problems, rewritten } = await assignAssetIds(app, { fix });
    return {
      changes: [
        ...assigned
          .filter((a) => own(a.path))
          .map((a) => `${a.id} ${a.path}${a.copyOf ? ` (a copy of ${a.copyOf})` : ""}`),
        ...rewritten.filter(own).map((file) => `Rewrote the references in ${file}`),
      ],
      problems: problems.filter((p) => own(p.path)).map((p) => `${p.path}: ${p.problem}.`),
    };
  });
}

/** What keeps the Project at `dir` from having an Asset Id in each file and reference; writes nothing. */
export function checkProjectIds(dir: string): Promise<string[]> {
  return withProjectApp(dir, async (app, own) => {
    const { assigned, problems } = await assignAssetIds(app, { dryRun: true });
    const broken = (await brokenAssetRefs(app)).filter((b) => own(b.file));
    return [
      ...assigned
        .filter((a) => own(a.path))
        .map((a) =>
          a.copyOf
            ? `${a.path}: is a copy of ${a.copyOf} with its Asset Id.`
            : `${a.path}: has no Asset Id.`,
        ),
      ...problems
        .filter((p) => own(p.path))
        // Told as broken references, with every file that has it.
        .filter((p) => !broken.some((b) => b.reason === "duplicate_id" && b.file === p.path))
        .map((p) => `${p.path}: ${p.problem}.`),
      ...broken
        .filter(
          (b) =>
            b.reason !== "duplicate_id" ||
            !assigned.some((a) => a.copyOf && b.candidates?.includes(a.path)),
        )
        .map(brokenRefText),
    ];
  });
}
