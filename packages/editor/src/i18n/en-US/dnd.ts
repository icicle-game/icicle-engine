import { formatters } from "../format.ts";

const f = formatters("en-US");

/** Drag and drop: drag previews, placing Assets, moving Entities and importing dropped files. */
export const dnd = {
  more: ({ n }: { n: number }): string => `+${f.integer(n)}`,
  placeAsset: "Place Asset",
  applyMaterial: "Apply Material",
  materialInInstance:
    "Can't apply a material to part of a scene instance: its scene rebuilds it on reload.",
  moveTo: "Move To…",
  searchParents: "Search for a new parent",
  requiresSelection: "Requires a selection",
  sceneRoot: "Scene Root",
  imported: ({ n }: { n: number }): string =>
    `Imported ${f.plural(n, { one: "# file", other: "# files" })}`,
  importFailed: ({ name }: { name: string }): string => `Couldn't import “${name}”.`,
  importUnsupported: "This host can't import files.",
};
