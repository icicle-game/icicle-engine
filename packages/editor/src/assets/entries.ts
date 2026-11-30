import { importSettingsSuffix } from "@icicle-engine/core";
import type { IconName } from "@icicle-engine/ui";

/** What `asset.kinds` and `asset.importers` say of the files they claim. */
export interface KindTable {
  readonly kinds: readonly { readonly id: string; readonly extensions: readonly string[] }[];
  readonly importers: readonly {
    readonly id: string;
    readonly extensions: readonly string[];
    readonly produces: readonly string[];
  }[];
}

/** A folder or a file the Assets Panel shows. */
export interface AssetEntry {
  /** Relative to the asset root, without a trailing `/`. */
  readonly path: string;
  readonly name: string;
  readonly folder: boolean;
  /** The file's kind, as `assetKind` names it; empty for a folder or a file nothing claims. */
  readonly kind: string;
}

export type AssetStripe =
  | "scene"
  | "mesh"
  | "material"
  | "texture"
  | "animation"
  | "audio"
  | "vfx"
  | "other";

/** The folder a path is in; `""` for the asset root. */
export const folderOf = (path: string): string => path.slice(0, Math.max(0, path.lastIndexOf("/")));

const extensionOf = (path: string): string => {
  const name = path.slice(path.lastIndexOf("/") + 1);
  const dot = name.lastIndexOf(".");
  return dot <= 0 ? "" : name.slice(dot).toLowerCase();
};

/**
 * The kind of a file: its authored Asset Kind, else the one Asset Kind its Importer makes, else the
 * Importer's own id (a model's `icicle.gltf`); empty when nothing claims it.
 */
export function assetKind(path: string, table: KindTable): string {
  const ext = extensionOf(path);
  const own = table.kinds.find((k) => k.extensions.includes(ext));
  if (own) return own.id;
  const importer = table.importers.find((i) => i.extensions.includes(ext));
  if (!importer) return "";
  return importer.produces.length === 1 ? (importer.produces[0] as string) : importer.id;
}

const LOOKS: Readonly<Record<string, { readonly icon: IconName; readonly stripe: AssetStripe }>> = {
  "icicle.scene": { icon: "scene", stripe: "scene" },
  "icicle.gltf": { icon: "model", stripe: "mesh" },
  "icicle.mesh": { icon: "mesh", stripe: "mesh" },
  "icicle.vrm": { icon: "avatar", stripe: "mesh" },
  "icicle.material": { icon: "material", stripe: "material" },
  "icicle.texture": { icon: "texture", stripe: "texture" },
  "icicle.image": { icon: "texture", stripe: "texture" },
  "icicle.animationClip": { icon: "animation", stripe: "animation" },
  "icicle.audio": { icon: "audio", stripe: "audio" },
  "icicle.vfx": { icon: "vfx", stripe: "vfx" },
};

/** A kind's icon and the asset type color of its tile's stripe; a plain file for any other. */
export const assetLook = (kind: string): { icon: IconName; stripe: AssetStripe } =>
  LOOKS[kind] ?? { icon: "file", stripe: "other" };

/** The Project's own files: no Import Settings and no package Assets (`@…`). */
export const projectFiles = (paths: readonly string[]): string[] =>
  paths.filter((p) => !p.startsWith("@") && !p.endsWith(importSettingsSuffix));

const byName = (a: AssetEntry, b: AssetEntry) =>
  a.name.toLowerCase().localeCompare(b.name.toLowerCase()) || a.name.localeCompare(b.name);

/**
 * What the Assets Panel shows in `folder`: its subfolders, then its files, by name; Import
 * Settings and package Assets (`@…`) are left out, and `made` adds folders that hold nothing yet.
 * With a filter, the files anywhere under `folder` whose name has each of its words, and of a kind
 * with each `t:` word in its id or icon.
 */
export function entriesIn(
  paths: readonly string[],
  folder: string,
  filter: string,
  table: KindTable,
  made: readonly string[] = [],
): AssetEntry[] {
  const under = folder === "" ? "" : `${folder}/`;
  const files = projectFiles(paths).filter((p) => p.startsWith(under));
  const file = (path: string): AssetEntry => ({
    path,
    name: path.slice(path.lastIndexOf("/") + 1),
    folder: false,
    kind: assetKind(path, table),
  });
  const words = filter.toLowerCase().split(/\s+/).filter(Boolean);
  if (words.length > 0) {
    const types = words.filter((w) => w.startsWith("t:")).map((w) => w.slice(2));
    const names = words.filter((w) => !w.startsWith("t:"));
    return files
      .map(file)
      .filter((e) => {
        const kind = `${e.kind} ${assetLook(e.kind).icon}`.toLowerCase();
        const name = e.name.toLowerCase();
        return names.every((w) => name.includes(w)) && types.every((t) => kind.includes(t));
      })
      .sort((a, b) => byName(a, b) || a.path.localeCompare(b.path));
  }
  const folders = new Set<string>();
  const here: AssetEntry[] = [];
  for (const p of [...files, ...made.filter((m) => m.startsWith(under)).map((m) => `${m}/`)]) {
    const rest = p.slice(under.length);
    const slash = rest.indexOf("/");
    if (slash >= 0) folders.add(under + rest.slice(0, slash));
    else here.push(file(p));
  }
  const dirs = [...folders].map(
    (path): AssetEntry => ({ path, name: path.slice(under.length), folder: true, kind: "" }),
  );
  return [...dirs.sort(byName), ...here.sort(byName)];
}
