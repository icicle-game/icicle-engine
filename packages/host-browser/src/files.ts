/** Host IO in the browser: the Project's files on the dev server. */
import {
  type AddressedPlugin,
  bakedAssetSource,
  defineAssetSource,
  definePlugin,
  type HostFiles,
  NotFoundError,
  type Optional,
  type Plugin,
} from "@icicle-engine/core";
import { fetchFile } from "./fetch-asset-source.ts";

export function toBase64(bytes: Uint8Array): string {
  let binary = "";
  // In chunks, so a large file does not overflow the argument list.
  for (let i = 0; i < bytes.length; i += 0x8000) {
    binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  }
  return btoa(binary);
}

/** What an App Worker asks the page for: a write, a move, a delete, or a listing of a directory, under the Project root. */
export type FileRequest =
  | { readonly op: "write"; readonly path: string; readonly base64: string }
  | { readonly op: "move"; readonly path: string; readonly to: string }
  | { readonly op: "remove"; readonly path: string }
  | { readonly op: "list"; readonly path: string };

/** The page's answer to one FileRequest. */
interface FileReply {
  readonly id: number;
  readonly paths?: readonly string[];
  readonly error?: string;
  /** "NotFoundError" when the file is missing. */
  readonly name?: string;
}

const asked = new Map<number, (reply: FileReply) => void>();
let nextAsk = 0;
let listening = false;

/** Asks the page, from the App Worker, to do one FileRequest. */
function askPage(request: FileRequest): Promise<Optional<readonly string[]>> {
  // A dedicated worker's global scope talks to the page like a MessagePort.
  const scope = globalThis as unknown as MessagePort;
  if (!listening) {
    listening = true;
    scope.addEventListener("message", ({ data }: MessageEvent<{ fileReply?: FileReply }>) => {
      if (!data?.fileReply) return;
      asked.get(data.fileReply.id)?.(data.fileReply);
      asked.delete(data.fileReply.id);
    });
  }
  return new Promise((resolve, reject) => {
    const id = ++nextAsk;
    asked.set(id, ({ paths, error, name }) =>
      error === undefined
        ? resolve(paths)
        : reject(name === "NotFoundError" ? new NotFoundError(error) : new Error(error)),
    );
    scope.postMessage({ fileRequest: { id, ...request } });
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
 * them, while writes, moves, deletes and listings go through the page on to the dev server.
 */
export function workerFiles(root: string): HostFiles & {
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
      void (await askPage({ op: "write", path, base64: toBase64(bytes) })),
    list: async (path) => [...((await askPage({ op: "list", path })) ?? [])],
    move: async (from, to) => void (await askPage({ op: "move", path: from, to })),
    remove: async (path) => void (await askPage({ op: "remove", path })),
  };
}

/** Serves the Project's asset root `dir` as the Asset Source `icicle.project`; `root` is the Project's URL. */
export const ProjectAssetsPlugin: Plugin<{ root: string; dir: string }> = definePlugin({
  name: "icicle.project",
  defaults: { root: "/", dir: "assets" },
  register({ root, dir }) {
    const files = workerFiles(root);
    const under = (path: string) => `${dir}/${path}`;
    return [
      defineAssetSource({
        id: "icicle.project",
        prefix: "",
        read: (path) => files.read(under(path)),
        write: (path, bytes) => files.write(under(path), bytes),
        list: () => files.list(dir),
        move: (from, to) => files.move(under(from), under(to)),
        watch(onChange) {
          // The page passes on the dev server's file changes, relative to the Project root.
          const scope = globalThis as unknown as MessagePort;
          const prefix = `${dir
            .split("/")
            .filter((s) => s !== "" && s !== ".")
            .join("/")}/`;
          const listener = ({ data }: MessageEvent<{ filesChanged?: readonly string[] }>) => {
            const paths = data?.filesChanged
              ?.filter((p) => p.startsWith(prefix))
              .map((p) => p.slice(prefix.length));
            if (paths?.length) onChange(paths);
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
    return [bakedAssetSource("icicle.baked", read)];
  },
});

/** BakedAssetsPlugin by address, so Task Pool Workers can import it again. */
export const bakedAssets = (root: string): AddressedPlugin => ({
  module: import.meta.url,
  export: "BakedAssetsPlugin",
  config: { root },
  plugin: BakedAssetsPlugin,
});
