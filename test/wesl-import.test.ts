import { readFileSync } from "node:fs";
import { glob } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { expect, test } from "vitest";

const root = fileURLToPath(new URL("..", import.meta.url));

// One file wraps the linker, so replacing wesl later touches only that file.
test("exactly one source file imports wesl", async () => {
  const importers: string[] = [];
  for await (const file of glob("{packages,examples,test}/**/*.ts", {
    cwd: root,
    exclude: (path) => path.includes("node_modules"),
  })) {
    if (
      /from\s+["']wesl(\/[^"']*)?["']|import\(\s*["']wesl/.test(readFileSync(root + file, "utf8"))
    ) {
      importers.push(file);
    }
  }

  expect(importers).toEqual(["packages/render/src/shaders/link-shader.ts"]);
});
