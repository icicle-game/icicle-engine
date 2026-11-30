/** Host IO in the browser: the Project's files on the dev server. */
import {
  type AddressedPlugin,
  type AssetManifest,
  bakedAssetSource,
  defineAssetSource,
  definePlugin,
  type HostFiles,
  NotFoundError,
  type Plugin,
  parseAssetManifest,
} from "@icicle-engine/core";
import { fetchFile } from "./fetch-file.ts";
import type {
  AssetIds,
  FileReply,
  FileRequest,
  PageToWorker,
  ProjectDirs,
  WorkerToPage,
} from "./worker-protocol.ts";

export type { FileReply, FileRequest };

/** The message-passing subset of a Worker global scope or MessagePort. */
export interface WorkerMessageScope {
  postMessage(message: unknown, transfer?: unknown[]): void;
  addEventListener(type: "message", listener: (event: MessageEvent) => void): void;
  removeEventListener(type: "message", listener: (event: MessageEvent) => void): void;
}

export function toBase64(bytes: Uint8Array): string {
  let binary = "";
  // In chunks, so a large file does not overflow the argument list.
  for (let i = 0; i < bytes.length; i += 0x8000) {
    binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  }
  return btoa(binary);
}

interface ScopeChannel {
  nextAsk: number;
  readonly asked: Map<number, (reply: FileReply) => void>;
}

/** Per-scope request state so multiple callers on one Worker scope share ids without globals. */
const channels = new WeakMap<WorkerMessageScope, ScopeChannel>();

function channelOf(scope: WorkerMessageScope): ScopeChannel {
  let channel = channels.get(scope);
  if (!channel) {
    channel = { nextAsk: 0, asked: new Map() };
    channels.set(scope, channel);
    const { asked } = channel;
    scope.addEventListener("message", ({ data }: MessageEvent<PageToWorker>) => {
      if (data?.kind !== "file-reply") return;
      asked.get(data.id)?.(data);
      asked.delete(data.id);
    });
  }
  return channel;
}

/** Asks the page, through `scope`, to do one FileRequest. */
function askPage(scope: WorkerMessageScope, request: FileRequest): Promise<FileReply> {
  const channel = channelOf(scope);
  return new Promise((resolve, reject) => {
    const id = ++channel.nextAsk;
    channel.asked.set(id, (reply) => {
      const { error, name } = reply;
      if (error === undefined) resolve(reply);
      else reject(name === "NotFoundError" ? new NotFoundError(error) : new Error(error));
    });
    const message: WorkerToPage = { kind: "file-request", id, request };
    scope.postMessage(message);
  });
}

const inside = (path: string): string => {
  if (path.startsWith("/") || path.split("/").includes("..")) {
    throw new RangeError(`"${path}" is outside the Project root.`);
  }
  return path;
};

/**
 * The App Worker's files under the Project root that the dev server serves at `root`: reads fetch
 * them, while writes, moves, deletes and listings go through `scope` to the page and dev server.
 */
export function workerFiles(
  root: string,
  scope: WorkerMessageScope = globalThis as unknown as WorkerMessageScope,
): HostFiles & {
  /** Moves a file as an Asset Source's `move` does. */
  move(from: string, to: string): Promise<void>;
  /** Deletes a file as an Asset Source's `remove` does. */
  remove(path: string): Promise<void>;
} {
  return {
    // Never from the HTTP cache: a file rewritten within one tick of the file system clock at the
    // same size keeps its ETag, so revalidating would read the old bytes.
    // `icicle-file` asks for the file itself, not for what the dev server makes of code.
    async read(path) {
      const url = new URL(inside(path).split("/").map(encodeURIComponent).join("/"), root);
      url.search = "icicle-file";
      return fetchFile(url, path, { cache: "no-store" });
    },
    write: async (path, bytes) =>
      void (await askPage(scope, { op: "write", path, base64: toBase64(bytes) })),
    list: async (path) => [...((await askPage(scope, { op: "list", path })).paths ?? [])],
    move: async (from, to) => void (await askPage(scope, { op: "move", path: from, to })),
    remove: async (path) => void (await askPage(scope, { op: "remove", path })),
  };
}

/** The Asset Sources of a Project's directories, assets then code. */
const sourceIds = ["icicle.project", "icicle.code"];

/** What `openAssets` read for the Asset Sources of the Project at each root, which answer at once. */
const openedIds = new Map<string, AssetIds>();
const openedManifests = new Map<string, AssetManifest>();

/**
 * Reads which file has which Asset Id of the Project at `root`, authored files being those with the
 * endings `authored`, or with `baked` its Asset Manifest, for the Asset Sources of an App not started
 * yet: they tell of it at once, on this thread alone. Resolves to whether the App may give files ids.
 */
export async function openAssets(
  root: string,
  authored: readonly string[],
  baked: boolean,
  scope: WorkerMessageScope,
): Promise<boolean> {
  if (!baked) {
    const { ids = [], readOnly = false } = await askPage(scope, { op: "ids", authored });
    openedIds.set(root, ids);
    return !readOnly;
  }
  const bytes = await fetchFile(new URL("baked/manifest.json", root), "baked/manifest.json");
  openedManifests.set(root, parseAssetManifest(new TextDecoder().decode(bytes)));
  return false;
}

/**
 * Serves the directories of the Project's assets and code as the Asset Sources `icicle.project` and
 * `icicle.code`; `root` is the Project's URL.
 */
export const ProjectAssetsPlugin: Plugin<{ root: string; dirs: string[] }> = definePlugin({
  name: "icicle.project",
  defaults: { root: "/", dirs: ["assets", "src"] },
  register({ root, dirs }) {
    const scope = globalThis as unknown as WorkerMessageScope;
    const files = workerFiles(root, scope);
    return dirs.map((dir, i) => {
      const prefix = `${dir}/`;
      const under = (path: string) => prefix + path;
      const within = <T>(path: string, f: (path: string) => T): T[] =>
        path.startsWith(prefix) ? [f(path.slice(prefix.length))] : [];
      return defineAssetSource({
        id: sourceIds[i] as string,
        prefix,
        read: (path) => files.read(under(path)),
        write: (path, bytes) => files.write(under(path), bytes),
        list: () => files.list(dir),
        ids: () =>
          (openedIds.get(root) ?? []).flatMap(([path, id]) =>
            within(path, (own) => [own, id] as const),
          ),
        move: (from, to) => files.move(under(from), under(to)),
        watch(onChange) {
          // The page passes on the dev server's file changes, relative to the Project root.
          const listener = ({ data }: MessageEvent<PageToWorker>) => {
            if (data?.kind !== "files-changed") return;
            const paths = data.paths.flatMap((path) => within(path, (own) => own));
            if (paths.length) onChange(paths);
          };
          scope.addEventListener("message", listener);
          return () => scope.removeEventListener("message", listener);
        },
        remove: (path) => files.remove(under(path)),
      });
    });
  },
});

/** ProjectAssetsPlugin by address, so Task Pool Workers can import it again. */
export const projectAssets = (root: string, dirs: ProjectDirs): AddressedPlugin => ({
  module: import.meta.url,
  export: "ProjectAssetsPlugin",
  config: { root, dirs: [...dirs] },
  plugin: ProjectAssetsPlugin,
});

/**
 * Serves what `icicle bake` wrote to `baked/` of the Project at `root` as baked Asset Sources mounted
 * where its directories are.
 */
export const BakedAssetsPlugin: Plugin<{ root: string; dirs: string[] }> = definePlugin({
  name: "icicle.baked",
  defaults: { root: "/", dirs: ["assets", "src"] },
  register({ root, dirs }) {
    const base = new URL("baked/", root);
    const read = (file: string) => fetchFile(new URL(file, base), file);
    const manifest = () => {
      const opened = openedManifests.get(root);
      if (!opened) throw new Error(`The Asset Manifest of "${root}" was not read.`);
      return opened;
    };
    return dirs.map((dir, i) =>
      bakedAssetSource(sourceIds[i] as string, `${dir}/`, read, manifest),
    );
  },
});

/** BakedAssetsPlugin by address, so Task Pool Workers can import it again. */
export const bakedAssets = (root: string, dirs: ProjectDirs): AddressedPlugin => ({
  module: import.meta.url,
  export: "BakedAssetsPlugin",
  config: { root, dirs: [...dirs] },
  plugin: BakedAssetsPlugin,
});
