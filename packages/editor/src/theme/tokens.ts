/**
 * The Editor's design tokens: the one place its colors, type, spacing and motion are written.
 * Components use them only as CSS variables, `bg.panel` as `var(--bg-panel)`.
 */

/** Opaque colors; text and controls sit on them, so each takes part in the contrast checks. */
export const color = {
  // Surfaces, darkest to lightest.
  "bg.input": "#121212",
  "bg.frame": "#141414",
  "bg.panel": "#1c1c1c",
  "bg.header": "#232323",
  "bg.overlay": "#262626",
  "control.bg": "#2c2c2c",
  "control.bg.hover": "#363636",
  "control.bg.active": "#404040",
  "row.bg.hover": "#262626",
  // Borders.
  "border.subtle": "#2e2e2e",
  "border.control": "#3d3d3d",
  "border.strong": "#737373",
  "border.overlay": "#3a3a3a",
  "slider.track": "#4a4a4a",
  "slider.thumb": "#e6e6e6",
  "slider.fill": "#2566c4",
  // Text and icons.
  "text.primary": "#e6e6e6",
  "text.secondary": "#b3b3b3",
  "text.muted": "#9e9e9e",
  "text.disabled": "#636363",
  "text.on-accent": "#ffffff",
  "text.on-selection-secondary": "#c7d6ec",
  "icon.default": "#b3b3b3",
  "icon.active": "#e6e6e6",
  // Accent, selection and focus: blue means selected or focused, never hovered.
  "accent.fg": "#6aa8ff",
  "accent.bg": "#2566c4",
  "accent.bg.hover": "#2d6fd3",
  "accent.bg.active": "#1f58ab",
  "selection.bg.focused": "#1d4f86",
  "selection.bg.unfocused": "#333333",
  "focus.ring": "#6aa8ff",
  "tab.indicator.unfocused": "#8a8a8a",
  "match.bg": "#2b4a73",
  // Meaning, always with an icon and words as well.
  "error.fg": "#ff7b72",
  "error.bg": "#3b1c1e",
  "warning.fg": "#e3b341",
  "warning.bg": "#362a12",
  "success.fg": "#56d364",
  "success.bg": "#15301f",
  "danger.bg": "#c0322b",
  "danger.bg.hover": "#cf3a32",
  // Axes, in fields and the viewport's Gizmo.
  "axis.x": "#ff5a5f",
  "axis.y": "#7ed321",
  "axis.z": "#4c9cff",
  "axis.w": "#b3b3b3",
  // Play mode, on the viewport's frame alone.
  "play.fg": "#b78cff",
  "play.bg": "#33214d",
  // The checkerboard under a translucent color swatch.
  "checker.a": "#808080",
  "checker.b": "#bfbfbf",
} as const;

/** Translucent effects, never under text. */
export const effect = {
  scrim: "rgba(0,0,0,0.5)",
  "dock.drop.bg": "rgba(106,168,255,0.16)",
  "shadow.overlay": "0 4px 16px rgba(0,0,0,0.45)",
  "shadow.floating": "0 12px 32px rgba(0,0,0,0.55)",
  "shadow.drag": "0 2px 8px rgba(0,0,0,0.4)",
} as const;

/** Type, a 4px spacing grid, sizes, radii and motion. */
export const scale = {
  "font.xs": "11px",
  "line.xs": "16px",
  "font.sm": "12px",
  "line.sm": "18px",
  "font.md": "13px",
  "line.md": "20px",
  "font.lg": "15px",
  "line.lg": "22px",
  "weight.regular": "400",
  "weight.medium": "500",
  "weight.semibold": "600",
  "space.2": "2px",
  "space.4": "4px",
  "space.6": "6px",
  "space.8": "8px",
  "space.12": "12px",
  "space.16": "16px",
  "space.24": "24px",
  "space.32": "32px",
  "size.control": "24px",
  "size.control.lg": "28px",
  "size.tab": "30px",
  "size.header": "28px",
  "size.toolbar": "36px",
  "size.statusbar": "24px",
  "size.icon": "16px",
  "size.icon.sm": "14px",
  "size.icon.lg": "32px",
  "size.indent": "12px",
  "radius.sm": "2px",
  "radius.control": "4px",
  "radius.overlay": "6px",
  "radius.floating": "8px",
  "radius.full": "999px",
  "duration.fast": "80ms",
  "duration.base": "120ms",
  "duration.slow": "180ms",
  "ease.standard": "cubic-bezier(0.2, 0, 0, 1)",
  "ease.exit": "cubic-bezier(0.4, 0, 1, 1)",
  "delay.tooltip": "600ms",
  // System CJK fonts first, the bundled Noto Sans SC when there is none; system-ui after them, so
  // Linux never picks a system-ui font without Han glyphs.
  "font.ui": `"Inter Variable", "PingFang SC", "Microsoft YaHei UI", "Noto Sans CJK SC", "Noto Sans SC Variable", system-ui, sans-serif`,
  "font.mono": `"JetBrains Mono Variable", ui-monospace, "Cascadia Mono", Menlo, "Noto Sans Mono CJK SC", "Noto Sans SC Variable", monospace`,
} as const;

/** `:root` with every token as a variable, and no motion where the OS asks for less. */
export function themeCss(): string {
  const vars = Object.entries({ ...color, ...effect, ...scale })
    .map(([name, value]) => `  --${name.replaceAll(".", "-")}: ${value};`)
    .join("\n");
  return `:root {
${vars}
  color-scheme: dark;
}
@media (prefers-reduced-motion: reduce) {
  :root { --duration-fast: 0ms; --duration-base: 0ms; --duration-slow: 0ms; }
}
`;
}
