import { spawnSync } from "node:child_process";
import { rmSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import type { Nullable } from "@icicle-engine/core";
import { expect, test } from "vitest";

const root = fileURLToPath(new URL("..", import.meta.url));

/** Lints one Editor source file with the given import line; returns what Biome reported. */
function lintEditorImport(specifier: string): { status: Nullable<number>; output: string } {
  const path = `packages/editor/src/import-probe-${process.pid}.ts`;
  writeFileSync(
    `${root}/${path}`,
    `import { createInspectionClient } from "${specifier}";\nexport const probe = createInspectionClient;\n`,
  );
  try {
    const biome = `${root}/node_modules/.bin/biome`;
    const result = spawnSync(biome, ["lint", "--max-diagnostics=50", path], {
      cwd: root,
      encoding: "utf8",
    });
    return { status: result.status, output: result.stdout + result.stderr };
  } finally {
    rmSync(`${root}/${path}`);
  }
}

test("the Editor may import the protocol client of core", () => {
  expect(lintEditorImport("@icicle-engine/core/protocol-client").status).toBe(0);
});

test("Biome rejects an Editor import of the core root entry", () => {
  const { status, output } = lintEditorImport("@icicle-engine/core");
  expect(status).not.toBe(0);
  expect(output).toContain("noRestrictedImports");
});
