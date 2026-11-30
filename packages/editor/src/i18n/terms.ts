/**
 * Words the Editor's text never uses, each in favor of a Glossary term (Studio for Editor, Level
 * for Scene, Details for Inspector…). A word that is banned only in one sense, such as Perspective
 * as a Layout or Node as an Entity, is not listed.
 */
export const BANNED_TERMS: readonly string[] = [
  "Studio",
  "IDE",
  "Workspace",
  "Solution",
  "Starter",
  "Boilerplate",
  "Level",
  "Map",
  "Prefab",
  "GameObject",
  "Game Object",
  "Actor",
  "Property",
  "Properties",
  "Attribute",
  "Singleton",
  "Content Folder",
  "Tool Window",
  "Pane",
  "Outliner",
  "Scene Graph",
  "Scene View",
  "Game Window",
  "Play View",
  "Details",
  "Content Browser",
  "Project Browser",
  "Output Log",
  "Dopesheet",
  "Sequencer",
  "Performance Monitor",
  "Quick Open",
  "Omnibox",
  "Hotkey",
  "Hotkeys",
  "Keybinding",
  "Skin",
  "Color Scheme",
  "Compact Mode",
  "Preferences",
  "Editor Settings",
  "Active Object",
  "PIE",
  "Play In Editor",
  "Simulate",
  "Manipulator",
  "Floor",
  "Draw Mode",
  "Shading Mode",
  "Debug View",
  "Welcome",
  "Launcher",
  "Hub",
  "Project Manager",
];

const patterns = BANNED_TERMS.map((term) => ({ term, pattern: new RegExp(`\\b${term}\\b`, "i") }));

/** The banned terms a text contains as whole words, ignoring case, in `BANNED_TERMS` order. */
export function bannedTerms(text: string): string[] {
  return patterns.filter(({ pattern }) => pattern.test(text)).map(({ term }) => term);
}
