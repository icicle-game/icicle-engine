import { readFileSync } from "node:fs";
import { join } from "node:path";
import {
  type AddressedPlugin,
  type AssetManifest,
  bakedAssetSource,
  type DefinedAssetSource,
  defineAssetSource,
  definePlugin,
  type HostFiles,
  type Optional,
  type Plugin,
  type ProjectManifest,
  parseAssetManifest,
  projectDirs,
  projectManifestFile,
} from "@icicle-engine/core";
import { assetIdScanner, rootFs } from "@icicle-engine/node-io";

/** A directory an Asset Source serves. */
export type AssetMount = {
  /** The Asset Source's id. */
  readonly id: string;
  /** What the Asset Paths of its files start with, up to their path from `root`. */
  readonly prefix: string;
  readonly root: string;
};

/** The directory `root` as the Asset Source `icicle.files`, mounted at the root. */
export const rootMount = (root: string): AssetMount => ({ id: "icicle.files", prefix: "", root });

/** The directories of the Project at `root`: its assets, at `assets` if given, and its code. */
export function projectMounts(
  root: string,
  manifest: ProjectManifest,
  assets?: Optional<string>,
): AssetMount[] {
  const [assetsDir, code] = projectDirs(manifest);
  return [
    { id: "icicle.files", prefix: `${assetsDir}/`, root: assets ?? join(root, assetsDir) },
    { id: "icicle.code", prefix: `${code}/`, root: join(root, code) },
  ];
}

/** Whether the file at an Asset Path is the Project's own: in its directories, or its Project Manifest. */
export const ownFile =
  (manifest: ProjectManifest) =>
  (path: string): boolean =>
    path === projectManifestFile || projectDirs(manifest).some((dir) => path.startsWith(`${dir}/`));

/** The mounts of the Project at `root` over what `icicle bake` made of them. */
export const bakedMounts = (root: string, manifest: ProjectManifest): AssetMount[] =>
  projectMounts(root, manifest).map(({ id, prefix }) => ({
    id: id === "icicle.files" ? "icicle.baked" : id,
    prefix,
    root: join(root, "baked"),
  }));

/** Serves directories as Asset Sources. */
export const AssetDirectoryPlugin: Plugin<{ mounts: readonly AssetMount[] }> = definePlugin({
  name: "icicle.files",
  defaults: { mounts: [] as readonly AssetMount[] },
  register: ({ mounts }) => mounts.map(fileAssetSource),
});

/** AssetDirectoryPlugin over `mounts`, by address, so Task Pool Workers can import it again. */
export const assetDirectories = (mounts: readonly AssetMount[]): AddressedPlugin => ({
  module: import.meta.url,
  export: "AssetDirectoryPlugin",
  config: { mounts },
  plugin: AssetDirectoryPlugin,
});

/** Serves what `icicle bake` wrote to directories as baked Asset Sources. */
export const BakedDirectoryPlugin: Plugin<{ mounts: readonly AssetMount[] }> = definePlugin({
  name: "icicle.baked",
  defaults: { mounts: [] as readonly AssetMount[] },
  register: ({ mounts }) =>
    mounts.map((mount) => {
      let manifest: Optional<AssetManifest>;
      return bakedAssetSource(mount.id, mount.prefix, fileAssetSource(mount).read, () => {
        manifest ??= parseAssetManifest(readFileSync(join(mount.root, "manifest.json"), "utf8"));
        return manifest;
      });
    }),
});

/** BakedDirectoryPlugin over `mounts`, by address, so Task Pool Workers can import it again. */
export const bakedDirectories = (mounts: readonly AssetMount[]): AddressedPlugin => ({
  module: import.meta.url,
  export: "BakedDirectoryPlugin",
  config: { mounts },
  plugin: BakedDirectoryPlugin,
});

/** An Asset Source over a directory; it reads and writes only inside its `root`. */
export function fileAssetSource({ id, prefix, root }: AssetMount): DefinedAssetSource {
  const files = rootFs(root, { label: "Asset Source root" });
  return defineAssetSource({
    id,
    prefix,
    read: files.read,
    write: files.write,
    list: () => files.list(),
    ids: assetIdScanner(root),
    move: files.move,
    remove: files.remove,
  });
}

/** Host IO over the directory `root`: the files under it, which a path cannot leave. */
export function nodeFiles(root: string): HostFiles {
  const files = rootFs(root, { label: "Project root" });
  return {
    read: files.read,
    write: files.write,
    list: files.list,
  };
}
