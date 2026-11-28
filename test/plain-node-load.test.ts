import { spawnSync } from "node:child_process";
import { readdirSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, test } from "vitest";

const packagesDir = fileURLToPath(new URL("../packages", import.meta.url));
const packages = readdirSync(packagesDir).map((dir) => {
  const cwd = resolve(packagesDir, dir);
  const { name } = JSON.parse(readFileSync(resolve(cwd, "package.json"), "utf8")) as {
    name: string;
  };
  return { name, cwd };
});
// Clients such as MCP import only the lightweight protocol client subpath.
const subpaths = [
  { name: "@icicle-engine/core/protocol-client", cwd: resolve(packagesDir, "core") },
];

// Headless runs and Task Pool workers import engine code with no loader but Node's type stripping.
test.each([...packages, ...subpaths])(
  "bare node imports $name by its package name",
  ({ name, cwd }) => {
    const { NODE_OPTIONS: _, ...env } = process.env;
    const result = spawnSync(
      process.execPath,
      ["--input-type=module", "--eval", `await import(${JSON.stringify(name)});`],
      { cwd, env, encoding: "utf8" },
    );
    expect(result.stderr).toBe("");
    expect(result.status).toBe(0);
  },
);
