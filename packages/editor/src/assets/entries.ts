import { assetLook } from "../icons.ts";
import { baseName } from "../paths.ts";
import type { AssetCatalogue } from "./catalogue.ts";

/** A folder or a file the Assets Panel shows. */
export interface AssetEntry {
  /** Relative to the asset root, without a trailing `/`. */
  readonly path: string;
  readonly name: string;
  readonly folder: boolean;
  /** The file's kind, as the catalogue names it; empty for a folder or a file nothing claims. */
  readonly kind: string;
}

const byName = (a: AssetEntry, b: AssetEntry) =>
  a.name.toLowerCase().localeCompare(b.name.toLowerCase()) || a.name.localeCompare(b.name);

/**
 * What the Assets Panel shows in `folder`: its subfolders, then its files, by name; `made`
 * adds folders that hold nothing yet. With a filter, the files anywhere under `folder` whose name has each of its words, and of a kind
 * with each `t:` word in its id or icon.
 */
export function entriesIn(
  { paths, kindOf }: Pick<AssetCatalogue, "paths" | "kindOf">,
  folder: string,
  filter: string,
  made: readonly string[] = [],
): AssetEntry[] {
  const under = folder === "" ? "" : `${folder}/`;
  const files = paths.filter((p) => p.startsWith(under));
  const file = (path: string): AssetEntry => ({
    path,
    name: baseName(path),
    folder: false,
    kind: kindOf(path),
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
