import { formatters } from "../format.ts";

const f = formatters("en-US");

/** The Inspector Panel: its header, component cards, scene settings and receipts. */
export const inspector = {
  name: "Name",
  visibility: "Visible",
  scene: "Scene",
  noSelection: "No selection — showing scene settings",
  selected: ({ count }: { count: number }): string =>
    f.plural(count, { one: "# entity", other: "# entities" }),
  componentActions: "Component Actions",
  pickAsset: "Pick Asset",
  none: "None",
  missing: "Missing",
  missingAsset: ({ id }: { id: string }): string => `Missing ${id}`,
  id: "ID",
  noSuchAsset: ({ type }: { type: string }): string =>
    `That isn't ${/^[AEIOU]/.test(type) ? "an" : "a"} ${type} of this project`,
  searchComponents: "Search components",
  searchAssets: "Search assets by name, path or ID",
  notEditable: "Requires an editor for this kind of value",
  noCopiedValues: "Requires values copied from this component",
  change: ({ field }: { field: string }): string => `Change ${field}`,
  reverted: ({ field }: { field: string }): string => `Reverted ${field}`,
  copied: ({ name }: { name: string }): string => `Copied ${name}`,
  shadingModel: "Shading Model",
  preview: "Preview",
  saved: "Saved",
  previewing: "Previewing",
  notSaved: "Not saved",
  nothingToEdit: "Nothing to edit in this kind of asset",
};
