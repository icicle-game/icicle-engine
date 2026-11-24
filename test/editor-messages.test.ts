import { readdirSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { enUS } from "@icicle-engine/editor/messages";
import { expect, test } from "vitest";

const src = fileURLToPath(new URL("../packages/editor/src/", import.meta.url));

/** The Editor's source outside its message catalogs, where every message must be read. */
const source = readdirSync(src, { recursive: true, encoding: "utf8" })
  .filter((path) => /\.tsx?$/.test(path) && !path.startsWith("i18n"))
  .map((path) => readFileSync(`${src}${path}`, "utf8"))
  .join("\n");

test("every message in the en-US catalog is read somewhere in the Editor", () => {
  const keys = Object.entries(enUS).flatMap(([section, messages]) =>
    Object.keys(messages).map((key) => `${section}.${key}`),
  );
  expect(keys.length).toBeGreaterThan(0);
  expect(
    keys.filter((key) => !new RegExp(`\\.${key.replace(".", "\\.")}\\b`).test(source)),
  ).toEqual([]);
});
