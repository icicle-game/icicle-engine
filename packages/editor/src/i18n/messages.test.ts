import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { expect, test } from "vitest";
import { enUS } from "./en-US/index.ts";

const src = join(import.meta.dirname, "..");

/** The Editor's own source, without the catalogs and tests. */
const source = readdirSync(src, { recursive: true, encoding: "utf8" })
  .filter((f) => f.endsWith(".ts") && !f.endsWith(".test.ts") && !f.startsWith("i18n"))
  .map((f) => readFileSync(join(src, f), "utf8"))
  .join("\n");

/** Messages written before the UI that shows them; each leaves this list when that UI uses it. */
const awaitingUse = new Set(["commands.requiresOpenScene"]);

/** Sections the Editor reads by a code, such as `msg.themeDiagnostics[d.code]`. */
const byCode = [
  "themeDiagnostics",
  "descriptions",
  "categories",
  "fieldGallery",
  "vfxNodes",
  "vfxPins",
  "vfxParams",
];

const keys = Object.entries(enUS).flatMap(([section, messages]) =>
  Object.keys(messages).map((key) => `${section}.${key}`),
);
const used = (key: string) => {
  const [section = ""] = key.split(".", 1);
  if (byCode.includes(section)) return source.includes(`.${section}[`);
  return new RegExp(`\\.${key.replace(".", "\\.")}\\b`).test(source);
};

test("every en-US message is read somewhere in the Editor's source", () => {
  expect(keys.filter((key) => !awaitingUse.has(key) && !used(key))).toEqual([]);
});

test("a message awaiting its UI is not yet read, and is in the catalog", () => {
  expect([...awaitingUse].filter((key) => used(key) || !keys.includes(key))).toEqual([]);
});
