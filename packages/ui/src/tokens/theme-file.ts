import {
  type JsonObject,
  type JsonValue,
  type Optional,
  parseToml,
  TomlSyntaxError,
  tomlText,
} from "@icicle-engine/core";
import type { UiColor } from "../ui-tree.ts";
import { colorText, oklchText, parseColor } from "./color.ts";
import { type ColorTokenName, deriveColorTokens } from "./derive.ts";
import { builtinTheme, DEFAULT_THEME_ID, type ThemeDefinition, type ThemeSeeds } from "./theme.ts";

/** What can be wrong in a user Theme file; the Editor's catalog has a text for each. */
export type ThemeDiagnosticCode =
  | "syntax"
  | "invalid-id"
  | "reserved-id"
  | "missing-mode"
  | "unknown-parent"
  | "broken-parent"
  | "extends-cycle"
  | "extends-too-deep"
  | "invalid-mode"
  | "wrong-type"
  | "out-of-range"
  | "invalid-color"
  | "unknown-key"
  | "unknown-token"
  | "low-contrast";

export type ThemeDiagnosticParams = Readonly<Record<string, string | number>>;

/** One problem in a Theme file, at a TOML key path such as `colors."surface.panel"` (empty for the whole file). */
export interface ThemeDiagnostic {
  readonly severity: "error" | "warning";
  readonly code: ThemeDiagnosticCode;
  readonly path: string;
  readonly params: ThemeDiagnosticParams;
  /** English, for the protocol and the CLI. */
  readonly message: string;
}

const messages: Record<ThemeDiagnosticCode, (p: ThemeDiagnosticParams) => string> = {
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

const diagnostic = (
  severity: ThemeDiagnostic["severity"],
  code: ThemeDiagnosticCode,
  path: string,
  params: ThemeDiagnosticParams = {},
): ThemeDiagnostic => ({ severity, code, path, params, message: messages[code](params) });

/** The seeds a Theme file sets, each replacing its parent's. */
export interface ThemeSeedsPatch {
  readonly mode?: Optional<ThemeSeeds["mode"]>;
  readonly base?: Optional<{ readonly hue?: Optional<number>; readonly chroma?: Optional<number> }>;
  readonly accent?: Optional<UiColor>;
  readonly highlight?: Optional<UiColor>;
  readonly contrast?: Optional<number>;
}

/** What one Theme file says, before `extends` is followed. */
export interface ThemeFileContent {
  readonly name?: Optional<string>;
  readonly extends?: Optional<string>;
  readonly seeds: ThemeSeedsPatch;
  readonly overrides: Partial<Record<ColorTokenName, UiColor>>;
}

/** A user Theme file: its id is the file name without `.toml`. */
export interface UserThemeFile {
  readonly id: string;
  readonly text: string;
  readonly path?: Optional<string>;
}

/** A Theme as the Editor lists it; `definition` is there unless it is broken. */
export interface ThemeEntry {
  readonly id: string;
  readonly name: string;
  readonly source: "builtin" | "user";
  readonly path?: Optional<string>;
  /** `broken` cannot be used; `warnings` is used with its diagnostics. */
  readonly status: "ok" | "warnings" | "broken";
  readonly diagnostics: readonly ThemeDiagnostic[];
  readonly definition?: Optional<ThemeDefinition>;
}

export type ThemeCatalog = readonly ThemeEntry[];

export const THEME_ID: RegExp = /^[a-z0-9][a-z0-9-]{0,63}$/;
const MAX_EXTENDS = 4;
const TOP_KEYS = ["name", "extends", "mode", "base", "accent", "highlight", "contrast", "colors"];

let tokenNames: Optional<ReadonlySet<string>>;
/** Every semantic color token name. */
function colorTokenNames(): ReadonlySet<string> {
  tokenNames ??= new Set(
    Object.entries(
      deriveColorTokens((builtinTheme(DEFAULT_THEME_ID) as ThemeDefinition).seeds, {}).color,
    ).flatMap(([group, value]) =>
      Array.isArray(value) ? [group] : Object.keys(value).map((key) => `${group}.${key}`),
    ),
  );
  return tokenNames;
}

const isTable = (v: unknown): v is JsonObject =>
  typeof v === "object" && v !== null && !Array.isArray(v);
const quoted = (key: string) => (/^[A-Za-z0-9_-]+$/.test(key) ? key : JSON.stringify(key));

/** Reads one Theme file; no content when the whole file is unusable. */
export function parseThemeFile(
  id: string,
  text: string,
): { content?: Optional<ThemeFileContent>; diagnostics: readonly ThemeDiagnostic[] } {
  if (!THEME_ID.test(id)) return { diagnostics: [diagnostic("error", "invalid-id", "", { id })] };
  if (builtinTheme(id)) return { diagnostics: [diagnostic("error", "reserved-id", "", { id })] };
  let doc: JsonObject;
  try {
    doc = parseToml(text);
  } catch (e) {
    if (!(e instanceof TomlSyntaxError)) throw e;
    const detail = e.message.replace(/^line \d+, column \d+: /, "");
    return {
      diagnostics: [diagnostic("error", "syntax", "", { line: e.line, column: e.column, detail })],
    };
  }
  const diagnostics: ThemeDiagnostic[] = [];
  const error = (code: ThemeDiagnosticCode, path: string, params?: ThemeDiagnosticParams) =>
    diagnostics.push(diagnostic("error", code, path, params));
  const string = (path: string, v: Optional<JsonValue>): Optional<string> => {
    if (v === undefined || typeof v === "string") return v;
    error("wrong-type", path, { expected: "string" });
    return undefined;
  };
  const number = (
    path: string,
    v: Optional<JsonValue>,
    min: number,
    max: number,
    below = false,
  ) => {
    if (v === undefined) return undefined;
    if (typeof v !== "number") return void error("wrong-type", path, { expected: "number" });
    if (v >= min && (below ? v < max : v <= max)) return v;
    return void error("out-of-range", path, { min, max });
  };
  const color = (path: string, v: Optional<JsonValue>): Optional<UiColor> => {
    const s = string(path, v);
    if (s === undefined) return undefined;
    const parsed = parseColor(s);
    if (!parsed) error("invalid-color", path, { value: s });
    return parsed;
  };

  const unknown: ThemeDiagnostic[] = [];
  for (const key of Object.keys(doc)) {
    if (!TOP_KEYS.includes(key))
      unknown.push(diagnostic("warning", "unknown-key", quoted(key), { key }));
  }
  const name = string("name", doc.name);
  const parent = string("extends", doc.extends);
  let mode: ThemeSeedsPatch["mode"];
  if (doc.mode === "dark" || doc.mode === "light") mode = doc.mode;
  else if (doc.mode !== undefined) error("invalid-mode", "mode", { value: String(doc.mode) });
  const contrast = number("contrast", doc.contrast, 0, 1);
  let base: ThemeSeedsPatch["base"];
  if (isTable(doc.base)) {
    base = {
      hue: number("base.hue", doc.base.hue, 0, 360, true),
      chroma: number("base.chroma", doc.base.chroma, 0, 0.04),
    };
    for (const key of Object.keys(doc.base)) {
      if (key !== "hue" && key !== "chroma") {
        unknown.push(diagnostic("warning", "unknown-key", `base.${quoted(key)}`, { key }));
      }
    }
  } else if (doc.base !== undefined) error("wrong-type", "base", { expected: "table" });
  const accent = color("accent", doc.accent);
  const highlight = color("highlight", doc.highlight);
  const overrides: Partial<Record<ColorTokenName, UiColor>> = {};
  if (isTable(doc.colors)) {
    for (const [token, value] of Object.entries(doc.colors)) {
      const path = `colors.${JSON.stringify(token)}`;
      if (!colorTokenNames().has(token)) {
        unknown.push(diagnostic("warning", "unknown-token", path, { token }));
        continue;
      }
      const parsed = color(path, value);
      if (parsed) overrides[token as ColorTokenName] = parsed;
    }
  } else if (doc.colors !== undefined) error("wrong-type", "colors", { expected: "table" });

  const defined = <T extends object>(o: T) =>
    Object.fromEntries(Object.entries(o).filter(([, v]) => v !== undefined)) as T;
  return {
    content: defined({
      name,
      extends: parent,
      seeds: defined({ mode, base: base && defined(base), accent, highlight, contrast }),
      overrides,
    }),
    diagnostics: [...diagnostics, ...unknown],
  };
}

/** Contrast floors the Theme's own overrides break, as warnings at the override's key path. */
function contrastWarnings(definition: ThemeDefinition): ThemeDiagnostic[] {
  const overridden = (name: ColorTokenName) => name in definition.overrides;
  return deriveColorTokens(definition.seeds, definition.overrides)
    .contrast.filter((c) => !c.pass)
    .map((c) =>
      diagnostic(
        "warning",
        "low-contrast",
        `colors.${JSON.stringify(overridden(c.fg) ? c.fg : c.bg)}`,
        {
          fg: c.fg,
          bg: c.bg,
          ratio: Math.round(c.ratio * 100) / 100,
          floor: c.floor,
        },
      ),
    );
}

/**
 * The built-in Themes, then the user's by id, each with `extends` followed (four Themes at most),
 * seeds and colors merged child over parent, and its diagnostics.
 */
export function resolveThemeCatalog(
  builtins: readonly ThemeDefinition[],
  files: readonly UserThemeFile[],
): ThemeCatalog {
  const parsed = new Map(files.map((f) => [f.id, { file: f, ...parseThemeFile(f.id, f.text) }]));
  const builtinOf = (id: string) => builtins.find((t) => t.id === id);
  const resolved = new Map<string, ThemeEntry>();

  function resolve(id: string): ThemeEntry {
    const done = resolved.get(id);
    if (done) return done;
    const { file, content, diagnostics } = parsed.get(id) as NonNullable<
      ReturnType<typeof parsed.get>
    >;
    const finish = (
      extra: readonly ThemeDiagnostic[],
      definition?: ThemeDefinition,
    ): ThemeEntry => {
      const all = [...diagnostics, ...extra];
      const entry: ThemeEntry = {
        id,
        name: content?.name ?? id,
        source: "user",
        ...(file.path !== undefined && { path: file.path }),
        status: !definition ? "broken" : all.length > 0 ? "warnings" : "ok",
        diagnostics: all,
        ...(definition && { definition }),
      };
      resolved.set(id, entry);
      return entry;
    };
    if (!content) return finish([]);
    const broken = (code: ThemeDiagnosticCode, params: ThemeDiagnosticParams) =>
      finish([diagnostic("error", code, "extends", params)]);

    // Walk the chain first, so a cycle is found before any Theme in it is resolved.
    const chain = [id];
    for (let next = content.extends; next !== undefined; ) {
      if (chain.length > MAX_EXTENDS) return broken("extends-too-deep", { max: MAX_EXTENDS });
      if (chain.includes(next))
        return broken("extends-cycle", { chain: [...chain, next].join(" → ") });
      if (builtinOf(next)) break;
      chain.push(next);
      next = parsed.get(next)?.content?.extends;
    }

    let parent: Optional<ThemeDefinition>;
    if (content.extends === undefined) {
      if (!content.seeds.mode) return finish([diagnostic("error", "missing-mode", "mode")]);
      parent = builtinTheme(DEFAULT_THEME_ID) as ThemeDefinition;
    } else {
      const name = content.extends;
      parent = builtinOf(name) ?? (parsed.has(name) ? resolve(name).definition : undefined);
      if (!parent)
        return broken(parsed.has(name) ? "broken-parent" : "unknown-parent", { parent: name });
    }
    // parseThemeFile leaves out every seed the file does not set.
    const { base, ...seeds } = content.seeds as Partial<Omit<ThemeSeeds, "base">> & {
      base?: Partial<ThemeSeeds["base"]>;
    };
    const definition: ThemeDefinition = {
      id,
      name: content.name ?? id,
      source: "user",
      seeds: { ...parent.seeds, ...seeds, base: { ...parent.seeds.base, ...base } },
      overrides: { ...parent.overrides, ...content.overrides },
    };
    return finish(contrastWarnings(definition), definition);
  }

  const users = [...files].sort((a, b) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
  return [
    ...builtins.map(
      (definition): ThemeEntry => ({
        id: definition.id,
        name: definition.name,
        source: "builtin",
        status: "ok",
        diagnostics: [],
        definition,
      }),
    ),
    ...users.map((f) => resolve(f.id)),
  ];
}

/** Canonical TOML of a Theme as a file of its own: every seed, and its color overrides. */
export function themeFileText(definition: ThemeDefinition): string {
  const { mode, base, accent, highlight, contrast } = definition.seeds;
  const colors = Object.fromEntries(
    Object.entries(definition.overrides).map(([name, c]) => [name, colorText(c as UiColor)]),
  );
  return tomlText({
    name: definition.name,
    mode,
    contrast,
    accent: oklchText(accent),
    highlight: oklchText(highlight),
    base: { hue: base.hue, chroma: base.chroma },
    ...(Object.keys(colors).length > 0 && { colors }),
  });
}
