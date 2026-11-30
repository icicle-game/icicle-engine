import { expect, test } from "vitest";
import { loadTextEngine } from "./index.ts";

test("the page's main thread loads the Text Engine and shapes with it", async () => {
  const engine = await loadTextEngine();
  expect(engine.shape("A中", { family: "ui", size: 12 }).every((g) => g.glyph !== 0)).toBe(true);
});

test("a Worker in Chromium shapes and renders every golden glyph byte for byte as Node does", async () => {
  const worker = new Worker(new URL("./glyph-worker.ts", import.meta.url), { type: "module" });
  const result = await new Promise<{ golden?: Record<string, string>; error?: string }>(
    (resolve, reject) => {
      worker.onmessage = (event) => resolve(event.data);
      worker.onerror = (event) => reject(new Error(event.message));
    },
  );
  worker.terminate();
  const response = await fetch(new URL("../test/golden/glyphs.json", import.meta.url));
  const golden = (await response.json()) as Record<string, string>;
  expect(result.error).toBeUndefined();
  expect(Object.keys(golden)).toHaveLength(384);
  expect(result.golden).toEqual(golden);
});
