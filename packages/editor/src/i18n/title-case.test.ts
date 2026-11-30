import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { expect, test } from "vitest";
import { enUS } from "./en-US/index.ts";
import { isSentenceCase, isTitleCase } from "./title-case.ts";

type Section = Record<string, unknown>;
const sections = enUS as unknown as Record<string, Section>;

/** Every parameter reads as "1", enough to render any function message for its case. */
const anyParams = new Proxy({}, { get: () => "1" });
const render = (message: unknown): string =>
  typeof message === "function" ? message(anyParams) : String(message);

const messages = Object.entries(sections).flatMap(([section, entries]) =>
  Object.entries(entries).map(([key, message]) => ({
    at: `${section}.${key}`,
    text: render(message),
  })),
);

const src = join(import.meta.dirname, "..");
const source = readdirSync(src, { recursive: true, encoding: "utf8" })
  .filter((f) => f.endsWith(".ts") && !f.endsWith(".test.ts") && !f.startsWith("i18n"))
  .map((f) => readFileSync(join(src, f), "utf8"))
  .join("\n");

/** The messages the Editor reads as a property, as `prop: (m) => m.<section>.<key>` or `prop: msg.<section>.<key>`. */
const readAs = (props: string) =>
  new Set(
    [
      ...source.matchAll(
        new RegExp(`\\b(?:${props}):\\s*(?:\\(\\w+\\)\\s*=>\\s*)?\\w+\\.(\\w+)\\.(\\w+)`, "g"),
      ),
    ].map(([, section, key]) => `${section}.${key}`),
  );

/** Menu names, Panel titles, common buttons and whatever the Editor shows as a title. */
const named = new Set(["menus", "panels", "common"]);
const titles = readAs("title");
const isName = ({ at }: { at: string }) =>
  named.has(at.slice(0, at.indexOf("."))) || titles.has(at);

/** Full sentences, disabled reasons (`Available …`, `Requires …`), descriptions and placeholders. */
const isReason = (text: string) => /^(Available|Requires) /.test(text);
const described = readAs("description|placeholder");
const isSentence = ({ at, text }: { at: string; text: string }) =>
  text.endsWith(".") || isReason(text) || described.has(at);

test("Title Case capitalizes every word but articles, conjunctions and short prepositions", () => {
  for (const title of [
    "Save Layout As…",
    "Reveal in File Manager",
    "Add from Assets…",
    "Snap to Grid",
    "Sub-Emitter",
    "Built-In Themes",
    "Show FPS",
    "About icicle",
  ]) {
    expect(isTitleCase(title), title).toBe(true);
  }
  for (const title of [
    "Save scene",
    "Reveal In File Manager",
    "Snap To Grid",
    "the Scene",
    "Go to",
  ]) {
    expect(isTitleCase(title), title).toBe(false);
  }
});

test("Sentence case capitalizes the first word, Panel names, acronyms and quoted names only", () => {
  for (const sentence of [
    "No entities in this scene.",
    "Select an entity in the Viewport",
    "Requires a selection",
    "“Default” isn't a project.",
    "The GPU is lost.",
    "Couldn't save “main.scene.toml”. Check that the folder is writable.",
  ]) {
    expect(isSentenceCase(sentence), sentence).toBe(true);
  }
  for (const sentence of [
    "No Entities in this scene.",
    "requires a selection",
    "Open The Theme",
    "Couldn't save “main.scene.toml”. check that the Folder is writable.",
  ]) {
    expect(isSentenceCase(sentence), sentence).toBe(false);
  }
});

test("menu names, Command titles, Panel titles and common buttons are in Title Case", () => {
  const names = messages.filter((m) => isName(m) && !isSentence(m));
  expect(names.length).toBeGreaterThan(0);
  expect(names.filter(({ text }) => !isTitleCase(text))).toEqual([]);
});

test("sentences, disabled reasons and descriptions are in Sentence case", () => {
  const sentences = messages.filter(isSentence);
  expect(sentences.length).toBeGreaterThan(0);
  expect(sentences.filter(({ text }) => !isSentenceCase(text))).toEqual([]);
});

test("a disabled reason ends without a period", () => {
  expect(messages.filter(({ text }) => isReason(text) && text.endsWith("."))).toEqual([]);
});

test("a title that asks for more input ends with an ellipsis", () => {
  expect(
    // An Undo Group's label, such as `Change Position`, names a done change and asks nothing.
    messages.filter(
      (m) => isName(m) && /^(Browse|Change|Rename)\b|\bAs$/.test(m.text) && !m.text.endsWith("…"),
    ),
  ).toEqual([]);
});
