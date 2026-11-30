import { describe, expect, test } from "vitest";
import { colorText, oklch, parseColor } from "./color.ts";
import { colorToken, deriveColorTokens } from "./derive.ts";
import { BUILTIN_THEMES, builtinTheme } from "./theme.ts";
import {
  parseThemeFile,
  resolveThemeCatalog,
  type ThemeEntry,
  themeFileText,
  type UserThemeFile,
} from "./theme-file.ts";

const fjord = `
name = "Fjord"
extends = "glacier"
contrast = 0.6
base = { hue = 220, chroma = 0.014 }
accent = "oklch(0.72 0.12 200)"
highlight = "#F3821D"

[colors]
"surface.panel" = "#161B21"
`;

const catalogOf = (...files: [id: string, text: string][]) =>
  resolveThemeCatalog(
    BUILTIN_THEMES,
    files.map(([id, text]): UserThemeFile => ({ id, text, path: `/themes/${id}.toml` })),
  );
const entry = (catalog: readonly ThemeEntry[], id: string): ThemeEntry => {
  const found = catalog.find((e) => e.id === id);
  if (!found) throw new Error(`no theme ${id}`);
  return found;
};
const codes = (e: ThemeEntry) => e.diagnostics.map((d) => [d.severity, d.code, d.path]);

describe("resolveThemeCatalog", () => {
  test("a user Theme extends a built-in one: its seeds replace the parent's one by one and its colors override derived tokens", () => {
    const catalog = catalogOf(["fjord", fjord]);
    expect(catalog.map((e) => e.id)).toEqual([...BUILTIN_THEMES.map((t) => t.id), "fjord"]);
    const theme = entry(catalog, "fjord");
    expect(theme).toMatchObject({
      name: "Fjord",
      source: "user",
      path: "/themes/fjord.toml",
      status: "ok",
      diagnostics: [],
    });
    const { seeds, overrides } = theme.definition ?? {};
    expect(seeds).toEqual({
      mode: "dark",
      base: { hue: 220, chroma: 0.014 },
      accent: oklch(0.72, 0.12, 200),
      highlight: parseColor("#F3821D"),
      contrast: 0.6,
    });
    expect(overrides).toEqual({ "surface.panel": parseColor("#161B21") });
  });

  test("a Theme without extends needs a mode and takes the default seeds for the rest", () => {
    const catalog = catalogOf(["dusk", 'mode = "light"\n'], ["none", 'accent = "#ff0000"\n']);
    expect(entry(catalog, "dusk").definition?.seeds).toEqual({
      ...builtinTheme("glacier")?.seeds,
      mode: "light",
    });
    expect(entry(catalog, "dusk").name).toBe("dusk");
    expect(entry(catalog, "none").status).toBe("broken");
    expect(entry(catalog, "none").definition).toBeUndefined();
    expect(codes(entry(catalog, "none"))).toEqual([["error", "missing-mode", "mode"]]);
  });

  test("extends reaches through user Themes, and the child wins seed by seed and color by color", () => {
    const catalog = catalogOf(
      [
        "child",
        'extends = "fjord"\nbase = { chroma = 0.02 }\n[colors]\n"text.secondary" = "#aaaaaa"\n',
      ],
      ["fjord", fjord],
    );
    const { seeds, overrides } = entry(catalog, "child").definition ?? {};
    expect(seeds?.base).toEqual({ hue: 220, chroma: 0.02 });
    expect(seeds?.contrast).toBe(0.6);
    expect(Object.keys(overrides ?? {}).sort()).toEqual(["surface.panel", "text.secondary"]);
  });

  test("extends that names no Theme, a broken one or a cycle leaves the Theme broken", () => {
    const catalog = catalogOf(
      ["a", 'extends = "b"\n'],
      ["b", 'extends = "a"\n'],
      ["orphan", 'extends = "nowhere"\n'],
      ["bad", "mode = \n"],
      ["heir", 'extends = "bad"\n'],
    );
    expect(codes(entry(catalog, "a"))).toEqual([["error", "extends-cycle", "extends"]]);
    expect(entry(catalog, "a").diagnostics[0]?.params).toEqual({ chain: "a → b → a" });
    expect(entry(catalog, "b").status).toBe("broken");
    expect(codes(entry(catalog, "orphan"))).toEqual([["error", "unknown-parent", "extends"]]);
    expect(codes(entry(catalog, "bad"))).toEqual([["error", "syntax", ""]]);
    expect(codes(entry(catalog, "heir"))).toEqual([["error", "broken-parent", "extends"]]);
    for (const id of ["a", "b", "orphan", "bad", "heir"]) {
      expect(entry(catalog, id).status).toBe("broken");
    }
  });

  test("extends follows at most four Themes", () => {
    const chain = (n: number) =>
      Array.from({ length: n }, (_, i): [string, string] => [
        `t${i}`,
        `extends = "${i === n - 1 ? "glacier" : `t${i + 1}`}"\n`,
      ]);
    expect(entry(catalogOf(...chain(4)), "t0").status).toBe("ok");
    expect(codes(entry(catalogOf(...chain(5)), "t0"))).toEqual([
      ["error", "extends-too-deep", "extends"],
    ]);
  });

  test("a file name that is no Theme id, or a built-in id, is broken", () => {
    const catalog = catalogOf(["Bad Name", 'mode = "dark"\n'], ["basalt", 'mode = "dark"\n']);
    expect(codes(entry(catalog, "Bad Name"))).toEqual([["error", "invalid-id", ""]]);
    expect(catalog.filter((e) => e.id === "basalt").map((e) => e.source)).toEqual([
      "builtin",
      "user",
    ]);
    expect(codes(catalog.filter((e) => e.id === "basalt")[1] as ThemeEntry)).toEqual([
      ["error", "reserved-id", ""],
    ]);
  });

  test("a wrong value falls back to the parent's, and the Theme stays usable with its errors listed", () => {
    const catalog = catalogOf([
      "odd",
      `extends = "glacier"
mode = "dim"
contrast = 2
base = { hue = 400, chroma = "lots" }
accent = "teal-ish"
highlight = 7
[colors]
"surface.app" = "nope"
`,
    ]);
    const odd = entry(catalog, "odd");
    expect(odd.status).toBe("warnings");
    expect(odd.definition?.seeds).toEqual(builtinTheme("glacier")?.seeds);
    expect(odd.definition?.overrides).toEqual({});
    expect(codes(odd)).toEqual([
      ["error", "invalid-mode", "mode"],
      ["error", "out-of-range", "contrast"],
      ["error", "out-of-range", "base.hue"],
      ["error", "wrong-type", "base.chroma"],
      ["error", "invalid-color", "accent"],
      ["error", "wrong-type", "highlight"],
      ["error", "invalid-color", 'colors."surface.app"'],
    ]);
    expect(odd.diagnostics[1]).toMatchObject({
      params: { min: 0, max: 1 },
      message: "Must be a number from 0 to 1.",
    });
  });

  test("unknown keys and token names are warnings and are ignored", () => {
    const catalog = catalogOf([
      "future",
      'extends = "glacier"\nsparkle = true\n[colors]\n"surface.hologram" = "#ffffff"\n',
    ]);
    const future = entry(catalog, "future");
    expect(future.status).toBe("warnings");
    expect(codes(future)).toEqual([
      ["warning", "unknown-key", "sparkle"],
      ["warning", "unknown-token", 'colors."surface.hologram"'],
    ]);
    expect(future.definition?.overrides).toEqual({});
  });

  test("an override that breaks a contrast floor is applied and reported as a warning with the measured ratio", () => {
    const catalog = catalogOf([
      "murky",
      'extends = "glacier"\n[colors]\n"text.primary" = "#303438"\n',
    ]);
    const murky = entry(catalog, "murky");
    expect(murky.status).toBe("warnings");
    expect(murky.definition?.overrides["text.primary"]).toEqual(parseColor("#303438"));
    const below = murky.diagnostics.find(
      (d) => d.code === "low-contrast" && d.params.bg === "surface.panel",
    );
    expect(below).toMatchObject({
      severity: "warning",
      path: 'colors."text.primary"',
      params: { fg: "text.primary", bg: "surface.panel", floor: 7 },
    });
    expect(below?.params.ratio).toBeLessThan(2);
    expect(below?.message).toMatch(/^text\.primary on surface\.panel is 1\.\d\d:1, below 7:1\.$/);
    expect(murky.diagnostics.every((d) => d.severity === "warning")).toBe(true);
  });

  test("built-in Themes come first, ok and without a path", () => {
    expect(catalogOf().map(({ id, source, status }) => [id, source, status])).toEqual(
      BUILTIN_THEMES.map((t) => [t.id, "builtin", "ok"]),
    );
  });
});

describe("parseThemeFile", () => {
  test("a syntax error names its line and column", () => {
    const { content, diagnostics } = parseThemeFile("x", 'mode = "dark"\nbase = { hue\n');
    expect(content).toBeUndefined();
    expect(diagnostics).toMatchObject([
      { severity: "error", code: "syntax", path: "", params: { line: 2 } },
    ]);
  });
});

describe("themeFileText", () => {
  test("writes canonical TOML that reads back to the same seeds and overrides", () => {
    const { definition } = entry(catalogOf(["fjord", fjord]), "fjord");
    if (!definition) throw new Error("fjord is broken");
    const text = themeFileText(definition);
    expect(text).toContain('name = "Fjord"');
    expect(text).toContain('mode = "dark"');
    // Seeds are written as OKLCH, so a seed picked in OKLCH reads back without a byte of drift.
    expect(text).toContain('accent = "oklch(0.72 0.12 200)"');
    expect(text).toMatch(/highlight = "oklch\([\d. ]+\)"/);
    const again = entry(catalogOf(["copy", text]), "copy");
    expect(again.status).toBe("ok");
    const tokens = (d: typeof definition) =>
      colorText(colorToken(deriveColorTokens(d.seeds, d.overrides).color, "surface.panel"));
    expect(again.definition && tokens(again.definition)).toBe(tokens(definition));
    expect(again.definition?.seeds.base).toEqual(definition.seeds.base);
    expect(again.definition?.seeds.contrast).toBe(0.6);
    expect(colorText(again.definition?.seeds.accent ?? [0, 0, 0, 0])).toBe(
      colorText(definition.seeds.accent),
    );
  });
});
