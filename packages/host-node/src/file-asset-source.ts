import {
  type AddressedPlugin,
  bakedAssetSource,
  type DefinedAssetSource,
  defineAssetSource,
  definePlugin,
  type HostFiles,
  type Plugin,
} from "@icicle-engine/core";
import { rootFs } from "@icicle-engine/node-io";

/** Serves the directory `root` as the Asset Source `icicle.files`. */
export const AssetDirectoryPlugin: Plugin<{ root: string }> = definePlugin({
  name: "icicle.files",
  defaults: { root: "." },
  register: ({ root }) => [fileAssetSource("icicle.files", root)],
});

/** AssetDirectoryPlugin over `root`, by address, so Task Pool Workers can import it again. */
export const assetDirectory = (root: string): AddressedPlugin => ({
  module: import.meta.url,
  export: "AssetDirectoryPlugin",
  config: { root },
  plugin: AssetDirectoryPlugin,
});

/** Serves what `icicle bake` wrote to the directory `root` as the baked Asset Source `icicle.baked`. */
export const BakedDirectoryPlugin: Plugin<{ root: string }> = definePlugin({
  name: "icicle.baked",
  defaults: { root: "." },
  register: ({ root }) => [
    bakedAssetSource("icicle.baked", fileAssetSource("icicle.baked", root).read),
  ],
});

/** BakedDirectoryPlugin over `root`, by address, so Task Pool Workers can import it again. */
export const bakedDirectory = (root: string): AddressedPlugin => ({
  module: import.meta.url,
  export: "BakedDirectoryPlugin",
  config: { root },
  plugin: BakedDirectoryPlugin,
});

/** An Asset Source over a directory, mounted at the root; it reads and writes only inside `root`. */
export function fileAssetSource(id: string, root: string): DefinedAssetSource {
  const files = rootFs(root, { label: "Asset Source root" });
  return defineAssetSource({
    id,
    prefix: "",
    read: files.read,
    write: files.write,
    list: () => files.list(),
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
