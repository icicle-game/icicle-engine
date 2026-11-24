import { spawnSync } from "node:child_process";
import { readdirSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, test } from "vitest";

const packagesDir = fileURLToPath(new URL("../packages", import.meta.url));
// The Editor's TSX needs the Solid compiler, and under Node its logic modules get solid-js's server
// build, which has no reactivity. Only the dev server loads the Editor; no Headless run or Task Pool
// Worker does.
const browserOnly = ["@icicle-engine/editor"];
const packages = readdirSync(packagesDir)
  .map((dir) => {
    const cwd = resolve(packagesDir, dir);
    const { name } = JSON.parse(readFileSync(resolve(cwd, "package.json"), "utf8")) as {
      name: string;
    };
    return { name, cwd };
  })
  .filter(({ name }) => !browserOnly.includes(name));
// Clients such as the Editor import only the protocol client. The Editor's messages are plain
// TypeScript, for the end-to-end tests to name what they look for.
const subpaths = [
  { name: "@icicle-engine/core/protocol-client", cwd: resolve(packagesDir, "core") },
  { name: "@icicle-engine/editor/messages", cwd: resolve(packagesDir, "editor") },
  { name: "@icicle-engine/editor/messages/zh-CN", cwd: resolve(packagesDir, "editor") },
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
