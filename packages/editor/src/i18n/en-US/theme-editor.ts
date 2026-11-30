import { formatters } from "../format.ts";

const f = formatters("en-US");

type Check = { fg: string; bg: string; ratio: string; floor: string };

/** The Theme Editor Panel: the seeds, the color overrides and the contrast report. */
export const themeEditor = {
  name: "Name",
  mode: "Mode",
  dark: "Dark",
  light: "Light",
  builtinNote: "Built-in theme — save a copy to keep changes",
  seeds: "Seeds",
  baseHue: "Base Hue",
  baseChroma: "Base Chroma",
  accent: "Accent",
  highlight: "Highlight",
  contrast: "Contrast",
  overrides: "Overrides",
  noOverrides: "No color overrides in this theme.",
  addOverride: "Add Override…",
  removeOverride: "Remove Override",
  searchTokens: "Search color tokens",
  report: "Contrast Report",
  allPass: ({ count }: { count: number }): string =>
    f.plural(count, { one: "The # pair passes", other: "All # pairs pass" }),
  failing: ({ count }: { count: number }): string =>
    f.plural(count, { one: "# pair fails", other: "# pairs fail" }),
  pass: ({ fg, bg, ratio, floor }: Check): string =>
    `${fg} on ${bg} · ${ratio}:1 · meets ${floor}:1`,
  fail: ({ fg, bg, ratio, floor }: Check): string =>
    `${fg} on ${bg} · ${ratio}:1 · needs ${floor}:1`,
  minimum: ({ floor }: { floor: string }): string => `≥ ${floor}`,
  unsaved: "Unsaved changes",
  discarded: ({ name }: { name: string }): string => `Discarded the unsaved changes to “${name}”.`,
  deleteTitle: ({ name }: { name: string }): string => `Delete “${name}”?`,
  deleteBody: ({ path }: { path: string }): string => `This removes ${path}.`,
  deleteTheme: "Delete Theme",
};
