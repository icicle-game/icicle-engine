import type { Optional } from "@icicle-engine/types";
import { isAssetId } from "./asset-id.ts";

/**
 * Which file has which Asset Id, and where the ids of files that are gone were. Of several files
 * with one id, the one known to have had it first has it; while none is known to, none has it.
 */
export interface AssetIndex {
  /** The file's Asset Id. */
  idOf(path: string): Optional<string>;
  /** The file with the id. */
  pathOf(id: string): Optional<string>;
  /** The Asset Id in the file's text, also when another file has it. */
  heldBy(path: string): Optional<string>;
  /** Every file with the id in its text, sorted. */
  holdersOf(id: string): readonly string[];
  /** The ids in the text of several files, sorted. */
  duplicates(): readonly string[];
  /** Where a file with the id was last. */
  lastPathOf(id: string): Optional<string>;
  /** The id last at `path` that is in no file now. */
  lostAt(path: string): Optional<string>;
  /** Whether a file has the id, or had it. */
  knows(id: string): boolean;
  /** Every file with an id in its text, and it. */
  held(): Iterable<readonly [path: string, id: string]>;
  /** Records together the ids files hold now, undefined for those holding none. */
  set(changes: Iterable<readonly [path: string, id: Optional<string>]>): void;
  /** The last-seen cache's text: a JSON object of paths by id. */
  seenText(): string;
  /** Takes the last-seen cache's text, for what is not known since; one it cannot read tells nothing. */
  recall(text: string): void;
}

/** Where a Project keeps the last-seen cache. */
export const assetIdsSeenFile = ".icicle/cache/asset-ids.json";

export function createAssetIndex(): AssetIndex {
  const byPath = new Map<string, string>();
  const byId = new Map<string, Set<string>>();
  /** The path each id was at last, when one file had it. */
  const seen = new Map<string, string>();
  const ownerOf = (id: string): Optional<string> => {
    const paths = byId.get(id);
    const last = seen.get(id);
    return last !== undefined && paths?.has(last) ? last : undefined;
  };
  return {
    idOf(path) {
      const id = byPath.get(path);
      return id !== undefined && ownerOf(id) === path ? id : undefined;
    },
    pathOf: ownerOf,
    heldBy: (path) => byPath.get(path),
    holdersOf: (id) => [...(byId.get(id) ?? [])].sort(),
    duplicates: () =>
      [...byId]
        .filter(([, paths]) => paths.size > 1)
        .map(([id]) => id)
        .sort(),
    lastPathOf: (id) => seen.get(id),
    lostAt(path) {
      for (const [id, at] of seen) if (at === path && !byId.has(id)) return id;
      return undefined;
    },
    knows: (id) => seen.has(id) || byId.has(id),
    held: () => byPath.entries(),
    set(changes) {
      const ids = new Set<string>();
      for (const [path, id] of changes) {
        const was = byPath.get(path);
        if (was === id) continue;
        if (was !== undefined) {
          ids.add(was);
          byPath.delete(path);
          byId.get(was)?.delete(path);
        }
        if (id === undefined) continue;
        ids.add(id);
        byPath.set(path, id);
        byId.set(id, (byId.get(id) ?? new Set()).add(path));
      }
      for (const id of ids) {
        const paths = byId.get(id);
        // Copies made at once, with no file known to have had the id, leave it nowhere.
        if (paths?.size === 1) seen.set(id, paths.values().next().value as string);
        if (paths?.size === 0) byId.delete(id);
      }
    },
    seenText() {
      const sorted = [...seen].sort(([a], [b]) => (a < b ? -1 : 1));
      return `${JSON.stringify(Object.fromEntries(sorted), null, 2)}\n`;
    },
    recall(text) {
      let json: unknown;
      try {
        json = JSON.parse(text);
      } catch {
        return;
      }
      if (typeof json !== "object" || json === null || Array.isArray(json)) return;
      for (const [id, path] of Object.entries(json)) {
        if (isAssetId(id) && typeof path === "string" && !seen.has(id)) seen.set(id, path);
      }
    },
  };
}
