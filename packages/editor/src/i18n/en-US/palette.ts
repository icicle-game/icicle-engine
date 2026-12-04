/** The Command Palette and the Quick Pick that shares its overlay. */
export const palette = {
  entry: ({ category, title }: { category: string; title: string }): string =>
    `${category}: ${title}`,
  recentlyUsed: "Recently Used",
  otherCommands: "Other Commands",
  noMatchingCommands: "No matching commands",
  noMatchingItems: "No matching items",
  goToAsset: "Go to Asset",
  goToEntity: "Go to Entity",
};

/** The Palette's prefix for each command category: a menu, a Panel or a group. */
export const categories = {
  help: "Help",
  file: "File",
  edit: "Edit",
  entity: "Entity",
  view: "View",
  window: "Window",
  play: "Play",
  viewport: "Viewport",
  game: "Game",
  hierarchy: "Hierarchy",
  inspector: "Inspector",
  assets: "Assets",
  console: "Console",
  timeline: "Timeline",
  "vfx-graph": "VFX Graph",
  profiler: "Profiler",
  lightmap: "Lightmap",
};
