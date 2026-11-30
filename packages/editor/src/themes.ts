import type { Optional } from "@icicle-engine/core";
import {
  colorText,
  deriveColorTokens,
  oklchText,
  type ThemeDiagnostic,
  type ThemeEntry,
  type UiColor,
} from "@icicle-engine/ui";
import type { Toast } from "./commands/registry.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import type { EditorState, EditorThemeInfo } from "./protocol.ts";

/** A Theme as `editor.state.theme.available` lists it. */
export function availableTheme(entry: ThemeEntry): EditorState["theme"]["available"][number] {
  return {
    id: entry.id,
    name: entry.name,
    ...(entry.definition && { mode: entry.definition.seeds.mode }),
    source: entry.source,
    ...(entry.path !== undefined && { path: entry.path }),
    status: entry.status,
    diagnostics: entry.diagnostics,
  };
}

const texts = (colors: Readonly<Record<string, UiColor>>) =>
  Object.fromEntries(Object.entries(colors).map(([name, c]) => [name, colorText(c)]));

/** A Theme in full, as `editor.theme` gives it. */
export function themeInfo(entry: ThemeEntry): EditorThemeInfo {
  const { definition } = entry;
  const base = {
    id: entry.id,
    name: entry.name,
    source: entry.source,
    ...(entry.path !== undefined && { path: entry.path }),
    status: entry.status,
    diagnostics: entry.diagnostics,
  };
  if (!definition) return base;
  const { seeds, overrides } = definition;
  const { color, contrast } = deriveColorTokens(seeds, overrides);
  const isColor = (v: unknown): v is UiColor => Array.isArray(v);
  const tokens = Object.fromEntries(
    Object.entries(color).flatMap(([group, value]) =>
      isColor(value)
        ? [[group, colorText(value)]]
        : Object.entries(value as Record<string, UiColor>).map(([key, c]) => [
            `${group}.${key}`,
            colorText(c),
          ]),
    ),
  );
  return {
    ...base,
    seeds: {
      mode: seeds.mode,
      base: { ...seeds.base },
      accent: oklchText(seeds.accent),
      highlight: oklchText(seeds.highlight),
      contrast: seeds.contrast,
    },
    overrides: texts(overrides as Record<string, UiColor>),
    tokens,
    contrast: contrast.map((c) => ({ ...c })),
  };
}

/**
 * The error Toast for a Theme the Editor wants and cannot use: missing, or broken with its first
 * error as the detail; `kept` when the Editor keeps the colors it last loaded.
 */
export function themeToast(id: string, entry: Optional<ThemeEntry>, kept: boolean): Toast {
  if (!entry) return { kind: "error", text: (m) => m.settings.themeNotFound({ id }) };
  const errors = entry.diagnostics.filter((d) => d.severity === "error");
  const args = { name: entry.name, errors: errors.length };
  const detail = firstError(entry);
  return {
    kind: "error",
    text: (m) => (kept ? m.settings.themeKept(args) : m.settings.themeBroken(args)),
    ...(detail && { detail }),
  };
}

/** The text of a Theme file's first error, at its key path; nothing when it has none. */
export function firstError(entry: ThemeEntry): Optional<(m: Messages) => string> {
  const first = entry.diagnostics.find((d) => d.severity === "error") as Optional<ThemeDiagnostic>;
  if (!first) return undefined;
  return (m) => {
    const text = m.themeDiagnostics[first.code](first.params);
    return first.path === "" ? text : m.settings.diagnosticAt({ path: first.path, text });
  };
}
