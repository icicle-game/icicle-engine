import { fileURLToPath } from "node:url";
import { expect, test } from "vitest";
import { engineModule } from "./engine-resolve.ts";

/** An engine at `root` whose packages have these `exports`, read without touching the disk. */
function engine(root: string, exports: Record<string, unknown>) {
  const base = new URL(root);
  const read = (file: URL) => {
    const name = /packages\/([^/]+)\/package\.json$/.exec(file.href)?.[1] ?? "";
    if (!(name in exports)) throw Object.assign(new Error(`ENOENT: ${file}`), { code: "ENOENT" });
    return JSON.stringify({ name: `@icicle-engine/${name}`, exports: exports[name] });
  };
  return (specifier: string) => engineModule(specifier, base, read)?.href;
}

const linux = engine("file:///opt/icicle%20editor/resources/app/", {
  core: { ".": "./src/index.ts", "./protocol-client": "./src/protocol-client.ts" },
  render: { ".": { browser: "./src/browser.ts", default: "./src/index.ts" } },
});

test("an engine package resolves to its own `.` export in the Bundled Engine", () => {
  expect(linux("@icicle-engine/core")).toBe(
    "file:///opt/icicle%20editor/resources/app/packages/core/src/index.ts",
  );
});

test("an engine subpath resolves to that package's export of the subpath", () => {
  expect(linux("@icicle-engine/core/protocol-client")).toBe(
    "file:///opt/icicle%20editor/resources/app/packages/core/src/protocol-client.ts",
  );
});

test("any specifier outside @icicle-engine is left to the ordinary resolver", () => {
  for (const specifier of [
    "vite",
    "@icicle-engine",
    "@icicle-engines/core",
    "./core.ts",
    "/core",
  ]) {
    expect(linux(specifier), specifier).toBeUndefined();
  }
});

test("a package the Bundled Engine lacks fails, naming it", () => {
  expect(() => linux("@icicle-engine/cloud")).toThrow(/@icicle-engine\/cloud/);
  expect(() => linux("@icicle-engine/../core")).toThrow(/@icicle-engine\/\.\.\/core/);
});

test("a subpath the package does not export fails, naming it", () => {
  expect(() => linux("@icicle-engine/core/src/app.ts")).toThrow(
    /@icicle-engine\/core\/src\/app\.ts/,
  );
});

test("an export that is not a plain string fails, naming it", () => {
  expect(() => linux("@icicle-engine/render")).toThrow(/@icicle-engine\/render/);
});

test("an engine package resolves under a Windows install directory with spaces", () => {
  const windows = engine("file:///C:/Program%20Files/icicle%20editor/resources/app/", {
    core: { ".": "./src/index.ts" },
  });
  const url = windows("@icicle-engine/core") ?? "";
  expect(url).toBe(
    "file:///C:/Program%20Files/icicle%20editor/resources/app/packages/core/src/index.ts",
  );
  expect(fileURLToPath(url, { windows: true })).toBe(
    "C:\\Program Files\\icicle editor\\resources\\app\\packages\\core\\src\\index.ts",
  );
});

test("in the repository, the Bundled Engine is the workspace's own packages", () => {
  expect(engineModule("@icicle-engine/core")?.href).toBe(
    import.meta.resolve("@icicle-engine/core"),
  );
  expect(engineModule("@icicle-engine/editor/messages")?.href).toBe(
    import.meta.resolve("@icicle-engine/editor/messages"),
  );
});
