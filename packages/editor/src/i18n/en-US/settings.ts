import { formatters } from "../format.ts";

const f = formatters("en-US");

const errors = (count: number) => f.plural(count, { one: "# error", other: "# errors" });

/** The Settings modal, the preferences it shows, and the user's Themes. */
export const settings = {
  title: "Settings",
  pageAppearance: "Appearance",
  pageKeymap: "Keymap",
  pageViewport: "Viewport",
  pageUpscaling: "Upscaling",
  language: "Language",
  theme: "Theme",
  customTheme: "Custom",
  openThemesFolder: "Open Themes Folder",
  density: "Density",
  densityDefault: "Default",
  densityCompact: "Compact",
  uiScale: "UI Scale",
  reduceMotion: "Reduce Motion",
  reduceMotionHint: "Changes snap into place instead of animating",
  searchKeymap: "Search keymap",
  searchByShortcut: "Search by Shortcut",
  keymapHint: "Click a command, then press its new shortcut.",
  pressShortcut: "Press a shortcut",
  keymapConflicts: "Shortcut Conflict",
  usedBy: ({ chord, name }: { chord: string; name: string }): string =>
    `${chord} is also used by “${name}”`,
  noMatchingShortcuts: "No matching commands",
  viewportHint: "Kept for the next session, except snapping.",
  cameraSpeed: "Camera Speed",
  viewMode: "View Mode",
  snapping: "Snapping",
  play: "Play",
  snapStep: "Snap Step",
  angleSnapStep: "Rotation Snap Step",
  upscalingEnabled: "Upscale the Viewport",
  upscaler: "Upscaler",
  upscalerAuto: "Auto",
  quality: "Quality",
  qualityNativeAa: "Native AA",
  qualityUltraQuality: "Ultra Quality",
  qualityQuality: "Quality",
  qualityBalanced: "Balanced",
  qualityPerformance: "Performance",
  qualityUltraPerformance: "Ultra Performance",
  upscalingRunning: "In Use",
  upscalingOff: "Off",
  noUpscaling: "The edited app doesn't render, so there is nothing to upscale.",
  languageSystem: ({ name }: { name: string }): string => `System (${name})`,
  unknownLanguage: ({ value }: { value: string }): string =>
    `The language “${value}” isn't available — using the system language.`,
  themeNotFound: ({ id }: { id: string }): string =>
    `Theme “${id}” isn't available. Check its file name in the themes folder.`,
  themeBroken: ({ name, errors: count }: { name: string; errors: number }): string =>
    `“${name}” has ${errors(count)}. Fix the theme file to use it.`,
  themeKept: ({ name, errors: count }: { name: string; errors: number }): string =>
    `“${name}” has ${errors(count)}. Keeping its last colors until the theme file is fixed.`,
  notSaved: "Couldn't save settings. Fix the syntax error in settings.toml to save them again.",
  keymapUnknownCommand: ({ id }: { id: string }): string =>
    `“${id}” in keymap.toml isn't a command — ignoring it.`,
  keymapBadShortcut: ({ id, chord }: { id: string; chord: string }): string =>
    `“${chord}” for “${id}” in keymap.toml isn't a shortcut — ignoring it.`,
  keymapConflictWarning: ({
    chord,
    first,
    second,
  }: {
    chord: string;
    first: string;
    second: string;
  }): string => `${chord} runs both ${first} and ${second}.`,
  diagnosticAt: ({ path, text }: { path: string; text: string }): string => `${path} — ${text}`,
};
