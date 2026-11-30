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
    read: (path) => fetchFile(new URL(inside(path), root), path, { cache: "no-store" }),
    write: async (path, bytes) =>
      void (await askPage(scope, { op: "write", path, base64: toBase64(bytes) })),
    list: async (path) => [...((await askPage(scope, { op: "list", path })).paths ?? [])],
    move: async (from, to) => void (await askPage(scope, { op: "move", path: from, to })),
    remove: async (path) => void (await askPage(scope, { op: "remove", path })),
  };
}

/** What `openAssets` read for the Asset Sources of the Project at each root, which answer at once. */
const openedIds = new Map<string, AssetIds>();
const openedManifests = new Map<string, AssetManifest>();

/**
 * Reads which file has which Asset Id of the Project at `root`, or with `baked` its Asset Manifest,
 * for the Asset Sources of an App built after: they tell of it at once, on this thread alone.
 * Resolves to whether the App may give files ids.
 */
export async function openAssets(
  root: string,
  baked: boolean,
  scope: WorkerMessageScope = globalThis as unknown as WorkerMessageScope,
): Promise<boolean> {
  if (!baked) {
    const { ids = [], readOnly = false } = await askPage(scope, { op: "ids" });
    openedIds.set(root, ids);
    return !readOnly;
  }
  const bytes = await fetchFile(new URL("baked/manifest.json", root), "baked/manifest.json");
  openedManifests.set(root, parseAssetManifest(new TextDecoder().decode(bytes)));
  return false;
}

/** Serves the Project's asset root `dir` as the Asset Source `icicle.project`; `root` is the Project's URL. */
export const ProjectAssetsPlugin: Plugin<{ root: string; dir: string }> = definePlugin({
  name: "icicle.project",
  defaults: { root: "/", dir: "assets" },
  register({ root, dir }) {
    const scope = globalThis as unknown as WorkerMessageScope;
    const files = workerFiles(root, scope);
    const under = (path: string) => `${dir}/${path}`;
    return [
      defineAssetSource({
        id: "icicle.project",
        prefix: "",
        read: (path) => files.read(under(path)),
        write: (path, bytes) => files.write(under(path), bytes),
        list: () => files.list(dir),
        ids: () => openedIds.get(root) ?? [],
        move: (from, to) => files.move(under(from), under(to)),
        watch(onChange) {
          // The page passes on the dev server's file changes, relative to the Project root.
          const prefix = `${dir
            .split("/")
            .filter((s) => s !== "" && s !== ".")
            .join("/")}/`;
          const listener = ({ data }: MessageEvent<PageToWorker>) => {
            if (data?.kind !== "files-changed") return;
            const paths = data.paths
              .filter((p) => p.startsWith(prefix))
              .map((p) => p.slice(prefix.length));
            if (paths.length) onChange(paths);
          };
          scope.addEventListener("message", listener);
          return () => scope.removeEventListener("message", listener);
        },
        remove: (path) => files.remove(under(path)),
      }),
    ];
  },
});

/** ProjectAssetsPlugin by address, so Task Pool Workers can import it again. */
export const projectAssets = (root: string, dir: string): AddressedPlugin => ({
  module: import.meta.url,
  export: "ProjectAssetsPlugin",
  config: { root, dir },
  plugin: ProjectAssetsPlugin,
});

/** Serves what `icicle bake` wrote to `baked/` of the Project at `root` as the baked Asset Source `icicle.baked`. */
export const BakedAssetsPlugin: Plugin<{ root: string }> = definePlugin({
  name: "icicle.baked",
  defaults: { root: "/" },
  register({ root }) {
    const base = new URL("baked/", root);
    const read = (file: string) => fetchFile(new URL(file, base), file);
    const manifest = () => {
      const opened = openedManifests.get(root);
      if (!opened) throw new Error(`The Asset Manifest of "${root}" was not read.`);
      return opened;
    };
    return [bakedAssetSource("icicle.baked", read, manifest)];
  },
});

/** BakedAssetsPlugin by address, so Task Pool Workers can import it again. */
export const bakedAssets = (root: string): AddressedPlugin => ({
  module: import.meta.url,
  export: "BakedAssetsPlugin",
  config: { root },
  plugin: BakedAssetsPlugin,
});
