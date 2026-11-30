import type { Optional } from "@icicle-engine/core";
import type { Messages } from "../i18n/en-US/index.ts";
import { baseName, folderOf } from "../paths.ts";
import type { AssetCatalogue } from "./catalogue.ts";

/** A folder or a file the Assets Panel shows. */
export interface AssetEntry {
  /** Relative to the asset root, without a trailing `/`. */
  readonly path: string;
  /** A file's without its ending, unless another of its folder has that name and is of that type. */
  readonly name: string;
  readonly folder: boolean;
  /** The file's kind, as the catalogue names it; empty for a folder or a file nothing claims. */
  readonly kind: string;
}

/** What files go by first: their name, or their type's. */
export type AssetOrder = "name" | "type";

type Files = Pick<AssetCatalogue, "paths" | "kindOf" | "split" | "lookOf">;

export interface EntriesOptions {
  /** Finds the files anywhere under the folder whose name has each word, of a type each `t:` word is of. */
  readonly text?: Optional<string>;
  /** Finds the files anywhere under the folder whose kind is one of these, if any. */
  readonly types?: Optional<ReadonlySet<string>>;
  readonly by?: Optional<AssetOrder>;
  /** Folders that hold nothing yet. */
  readonly made?: Optional<readonly string[]>;
}

const compare = (a: string, b: string) =>
  a.toLowerCase().localeCompare(b.toLowerCase()) || a.localeCompare(b);
const within = (paths: readonly string[], folder: string) =>
  folder === "" ? paths : paths.filter((p) => p.startsWith(`${folder}/`));

/**
 * What the Assets Panel shows in `folder`: its subfolders by name, then its files in order; with a
 * filter, the files it finds.
 */
export function entriesIn(
  assets: Files,
  msg: Messages,
  folder: string,
  { text = "", types, by = "name", made = [] }: EntriesOptions = {},
): AssetEntry[] {
  const files = within(assets.paths, folder).map((path) => {
    const [stem] = assets.split(path);
    const kind = assets.kindOf(path);
    return { path, stem, kind, same: `${kind}\n${stem}` };
  });
  const count = new Map<string, number>();
  for (const { same } of files) count.set(same, (count.get(same) ?? 0) + 1);
  const file = ({ path, stem, kind, same }: (typeof files)[number]): AssetEntry => ({
    path,
    name: baseName(count.get(same) === 1 ? stem : path),
    folder: false,
    kind,
  });
  const looks = new Map(files.map(({ kind }) => [kind, assets.lookOf(kind)]));
  const byName = (a: AssetEntry, b: AssetEntry) => compare(a.name, b.name);
  const byType = (a: AssetEntry, b: AssetEntry) =>
    compare(looks.get(a.kind)?.label(msg) ?? "", looks.get(b.kind)?.label(msg) ?? "");
  const inOrder = (a: AssetEntry, b: AssetEntry) =>
    (by === "type" ? byType(a, b) || byName(a, b) : byName(a, b) || byType(a, b)) ||
    a.path.localeCompare(b.path);

  const words = text.toLowerCase().split(/\s+/).filter(Boolean);
  if (words.length > 0 || types?.size) {
    const typed = words.filter((w) => w.startsWith("t:")).map((w) => w.slice(2));
    const named = words.filter((w) => !w.startsWith("t:"));
    return files
      .filter(({ path, kind }) => {
        const name = baseName(path).toLowerCase();
        return (
          (!types?.size || types.has(kind)) &&
          named.every((w) => name.includes(w)) &&
          typed.every((w) => looks.get(kind)?.matches(w, msg))
        );
      })
      .map(file)
      .sort(inOrder);
  }
  const under = folder === "" ? 0 : folder.length + 1;
  const folders = new Set<string>();
  for (const p of [...files.map((f) => f.path), ...within(made, folder).map((m) => `${m}/`)]) {
    const slash = p.indexOf("/", under);
    if (slash >= 0) folders.add(p.slice(0, slash));
  }
  const dirs = [...folders].map(
    (path): AssetEntry => ({ path, name: baseName(path), folder: true, kind: "" }),
  );
  const here = files.filter(({ path }) => folderOf(path) === folder).map(file);
  return [...dirs.sort(byName), ...here.sort(inOrder)];
}

/** The kinds of the files under `folder`, in the order of their types' labels. */
export function typesIn(assets: Files, msg: Messages, folder: string): string[] {
  const label = (kind: string) => assets.lookOf(kind).label(msg);
  return [...new Set(within(assets.paths, folder).map((p) => assets.kindOf(p)))].sort((a, b) =>
    compare(label(a), label(b)),
  );
}
