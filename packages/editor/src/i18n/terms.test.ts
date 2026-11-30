import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { expect, test } from "vitest";
import { BANNED_TERMS, bannedTerms } from "./terms.ts";

const i18n = import.meta.dirname;

/** The text of every string and template literal in each catalog's source, `${…}` left out. */
const catalogTexts = readdirSync(i18n, { withFileTypes: true })
  .filter((entry) => entry.isDirectory())
  .flatMap((dir) =>
    readdirSync(join(i18n, dir.name))
      .filter((file) => file.endsWith(".ts"))
      .flatMap((file) => {
        const source = readFileSync(join(i18n, dir.name, file), "utf8");
        return [...source.matchAll(/"(?:[^"\\\n]|\\.)*"|`(?:[^`\\]|\\.)*`/g)].map((m) => ({
          where: `${dir.name}/${file}`,
          text: m[0].slice(1, -1).replace(/\$\{[^}]*\}/g, ""),
        }));
      }),
  );

test("bannedTerms finds a banned term as a whole word in any case, and nothing inside a longer word", () => {
  expect(bannedTerms("Open the Content Browser")).toEqual(["Content Browser"]);
  expect(bannedTerms("Edit hotkeys or a prefab")).toEqual(["Prefab", "Hotkeys"]);
  expect(bannedTerms("Mapping levels of detail for the studios")).toEqual([]);
});

test("the catalogs use the Glossary's words, never a banned term", () => {
  expect(BANNED_TERMS.length).toBeGreaterThan(0);
  expect(
    catalogTexts.flatMap(({ where, text }) => bannedTerms(text).map((term) => `${where}: ${term}`)),
  ).toEqual([]);
});

test("the catalogs have no exclamation mark and no three-dot ellipsis", () => {
  expect(catalogTexts.filter(({ text }) => /[!！]|\.\.\./.test(text))).toEqual([]);
});

test("an ellipsis ends a message and follows a word, never a space", () => {
  expect(catalogTexts.filter(({ text }) => /…./.test(text) || / …/.test(text))).toEqual([]);
});
