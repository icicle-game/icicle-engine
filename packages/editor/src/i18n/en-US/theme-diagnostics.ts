import type { ThemeDiagnosticCode, ThemeDiagnosticParams } from "@icicle-engine/ui";

/** What is wrong in a Theme file, by diagnostic code; its TOML key path is shown beside it. */
export const themeDiagnostics: Record<ThemeDiagnosticCode, (p: ThemeDiagnosticParams) => string> = {
  syntax: (p) => `The file isn't valid TOML at line ${p.line}, column ${p.column}: ${p.detail}`,
  "invalid-id": () =>
    "The file name isn't a theme id. Use lowercase letters, digits and hyphens, starting with a letter or digit.",
  "reserved-id": (p) => `“${p.id}” is a built-in theme. Rename the file and extend “${p.id}”.`,
  "missing-mode": () => 'Set mode to "dark" or "light", or extend another theme.',
  "unknown-parent": (p) => `There's no theme “${p.parent}” to extend.`,
  "broken-parent": (p) => `“${p.parent}” has errors, so this theme can't extend it.`,
  "extends-cycle": (p) => `Themes extend each other in a cycle: ${p.chain}.`,
  "extends-too-deep": (p) => `The extends chain is longer than ${p.max} themes.`,
  "invalid-mode": () => 'Must be "dark" or "light".',
  "wrong-type": (p) => `Must be a ${p.expected}.`,
  "out-of-range": (p) => `Must be a number from ${p.min} to ${p.max}.`,
  "invalid-color": (p) => `“${p.value}” isn't a color. Use #rgb, #rrggbb, #rrggbbaa or oklch().`,
  "unknown-key": (p) => `Unknown key “${p.key}”, ignored.`,
  "unknown-token": (p) => `Unknown color token “${p.token}”, ignored.`,
  "low-contrast": (p) => `${p.fg} on ${p.bg} is ${p.ratio}:1, below ${p.floor}:1.`,
};
