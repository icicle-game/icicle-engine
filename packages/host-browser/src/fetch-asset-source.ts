import type { AssetSource } from "@icicle-engine/core";

/** A read-only Asset Source mounted at the root that fetches each path relative to `base`, which ends with `/`. */
export function fetchAssetSource(id: string, base: string | URL): AssetSource {
  return {
    id,
    prefix: "",
    read: async (path) => {
      const response = await fetch(new URL(path, base));
      if (!response.ok) {
        throw new Error(
          `"${path}" could not be fetched: ${response.status} ${response.statusText}`.trimEnd(),
        );
      }
      return new Uint8Array(await response.arrayBuffer());
    },
  };
}
