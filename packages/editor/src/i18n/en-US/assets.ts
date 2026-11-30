import { formatters } from "../format.ts";

const f = formatters("en-US");

/** The Assets Panel: its breadcrumb, filter, tiles and rows, its commands and its delete dialog. */
export const assets = {
  filter: "Filter assets",
  fileName: "File name",
  file: "File",
  typed: ({ name, type }: { name: string; type: string }): string => `${name}, ${type}`,
  inFolder: ({ name, folder }: { name: string; folder: string }): string => `${name} · ${folder}`,
  named: ({ name, type }: { name: string; type: string }): string => `${name} (${type})`,
  manifest: "Project Manifest",
  where: ({ type, folder }: { type: string; folder: string }): string => `${type} · ${folder}`,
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
  copyId: "Copy Asset ID",
  copyReference: "Copy Reference",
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
  searchAssets: "Search assets by name, path or ID",
  requiresAsset: "Requires a selected asset",
  requiresId: "Requires an asset with an ID",
  requiresType: "Requires an asset of a known type",
  requiresFile: "Requires an asset whose file exists",
  requiresFolder: "Available inside a folder",
  requiresHistory: "Requires another folder to go to",
  /** Two names within the quotes of the message around them. */
  listed: ({ first, next }: { first: string; next: string }): string => `${first}”, “${next}`,
  more: ({ n }: { n: number }): string => ` and ${f.integer(n)} more`,
  deleteTitle: ({ names, more }: { names: string; more: string }): string =>
    `Delete “${names}”${more}?`,
  breaks: ({ names, more }: { names: string; more: string }): string =>
    `Breaks references in “${names}”${more}`,
  deleteBody: "This can't be undone. References to it in other assets will break.",
  notSaved: ({ name }: { name: string }): string => `Couldn't save “${name}”.`,
  copiedId: "Copied asset ID",
  copiedReference: "Copied reference",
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
