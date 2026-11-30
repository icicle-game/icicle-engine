import { formatters } from "../format.ts";

const f = formatters("en-US");

/** The Assets Panel: its breadcrumb, filter, tiles and rows, its commands and its delete dialog. */
export const assets = {
  filter: "Filter assets",
  fileName: "File name",
  file: "File",
  typed: ({ name, type }: { name: string; type: string }): string => `${name}, ${type}`,
  name: "Name",
  type: "Type",
  types: "Types",
  sortBy: "Sort By",
  sortName: "Sort by Name",
  sortType: "Sort by Type",
  empty: "This folder is empty.",
  noMatches: "No assets match the filter.",
  open: "Open",
  rename: "Rename…",
  duplicate: "Duplicate",
  delete: "Delete…",
  copyPath: "Copy Path",
  reveal: "Reveal in File Manager",
  import: "Import…",
  move: "Move to Folder",
  searchFolders: "Search for a folder",
  parentFolder: "Go to Parent Folder",
  back: "Back",
  forward: "Forward",
  newFolder: "New Folder",
  newMenu: "New",
  newMaterial: "New Material",
  newScene: "New Scene",
  filterAssets: "Filter Assets",
  toggleView: "Toggle Grid and List",
  quickOpen: "Go to Asset…",
  select: "Select Assets",
  searchAssets: "Search assets by path",
  requiresAsset: "Requires a selected asset",
  requiresFolder: "Available inside a folder",
  requiresHistory: "Requires another folder to go to",
  deleteTitle: ({ n, name }: { n: number; name: string }): string =>
    n === 1 ? `Delete “${name}”?` : `Delete ${f.integer(n)} assets?`,
  deleteBody: "This can't be undone. References to it in other assets will break.",
  notSaved: ({ name }: { name: string }): string => `Couldn't save “${name}”.`,
  copiedPath: "Copied path",
  deleted: ({ n }: { n: number }): string =>
    `Deleted ${f.plural(n, { one: "# asset", other: "# assets" })}`,
};

/** The names of the engine's Asset Kinds and Importers, by id. */
export const assetTypes = {
  "icicle.scene": "Scene",
  "icicle.material": "Material",
  "icicle.vfx": "VFX Effect",
  "icicle.animationClip": "Animation Clip",
  "icicle.mesh": "Mesh",
  "icicle.texture": "Texture",
  "icicle.gltf": "Model",
  "icicle.vrm": "VRM",
};
