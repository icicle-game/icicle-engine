import { execFile } from "node:child_process";
import { readdirSync, readFileSync } from "node:fs";
import { cp, mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { expect, onTestFinished, test } from "vitest";
import { engineModule, engineTsconfig } from "./engine-resolve.ts";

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
  expect(engineModule("@icicle-engine/types")?.href).toBe(
    import.meta.resolve("@icicle-engine/types"),
  );
  expect(engineModule("@icicle-engine/editor/messages")?.href).toBe(
    import.meta.resolve("@icicle-engine/editor/messages"),
  );
});

test("the engine tsconfig inlines the engine's own compiler options and maps every export of every package to its file", () => {
  const read = (file: URL) =>
    file.href.endsWith("/tsconfig.base.json")
      ? JSON.stringify({ compilerOptions: { target: "es2024", strict: true, composite: true } })
      : JSON.stringify({
          exports: {
            a: { ".": "./src/index.ts", "./client": "./src/client.ts" },
            b: { ".": "./src/main.ts" },
          }[/packages\/([^/]+)\/package\.json$/.exec(file.href)?.[1] ?? ""],
        });
  const text = engineTsconfig(new URL("file:///opt/icicle%20editor/resources/app/"), read, [
    "a",
    "b",
  ]);
  expect(text).toBe(`{
  "compilerOptions": {
    "target": "es2024",
    "strict": true,
    "composite": false,
    "emitDeclarationOnly": false,
    "isolatedDeclarations": false,
    "noEmit": true,
    "types": [
      "/opt/icicle editor/resources/app/node_modules/@webgpu/types"
    ],
    "paths": {
      "@icicle-engine/a": [
        "/opt/icicle editor/resources/app/packages/a/src/index.ts"
      ],
      "@icicle-engine/a/client": [
        "/opt/icicle editor/resources/app/packages/a/src/client.ts"
      ],
      "@icicle-engine/b": [
        "/opt/icicle editor/resources/app/packages/b/src/main.ts"
      ]
    }
  }
}
`);
});

test("the engine tsconfig names the engine's files under a Windows install directory by drive letter, with forward slashes, and has no extends", () => {
  const read = (file: URL) =>
    file.href.endsWith("/tsconfig.base.json")
      ? JSON.stringify({ compilerOptions: { target: "es2024" } })
      : JSON.stringify({ exports: { ".": "./src/index.ts" } });
  const root = new URL("file:///C:/Program%20Files/icicle%20editor/resources/app/");
  const { extends: base, compilerOptions } = JSON.parse(engineTsconfig(root, read, ["core"]));
  const files = "C:/Program Files/icicle editor/resources/app";
  expect([base, compilerOptions.target, compilerOptions.types, compilerOptions.paths]).toEqual([
    undefined,
    "es2024",
    [`${files}/node_modules/@webgpu/types`],
    { "@icicle-engine/core": [`${files}/packages/core/src/index.ts`] },
  ]);
});

test("an export that names no plain file, which the engine loads none for, is left out of the paths", () => {
  const read = (file: URL) =>
    file.href.endsWith("/tsconfig.base.json")
      ? JSON.stringify({ compilerOptions: {} })
      : JSON.stringify({
          exports: { ".": "./src/index.ts", "./browser": { browser: "./src/browser.ts" } },
        });
  const { compilerOptions } = JSON.parse(
    engineTsconfig(new URL("file:///opt/icicle/"), read, ["render"]),
  );
  expect(compilerOptions.paths).toEqual({
    "@icicle-engine/render": ["/opt/icicle/packages/render/src/index.ts"],
  });
});

test("in the repository, the engine tsconfig maps every export of every package to the file the engine loads", () => {
  const packages = new URL("../../", import.meta.url);
  const specifiers = readdirSync(packages).flatMap((name) => {
    const { exports } = JSON.parse(readFileSync(new URL(`${name}/package.json`, packages), "utf8"));
    return Object.keys(exports).map((subpath) => `@icicle-engine/${name}${subpath.slice(1)}`);
  });
  const { compilerOptions } = JSON.parse(engineTsconfig());
  expect(Object.keys(compilerOptions.paths).sort()).toEqual(specifiers.sort());
  expect(compilerOptions.paths).toHaveProperty("@icicle-engine/types");
  for (const specifier of specifiers) {
    expect(compilerOptions.paths[specifier], specifier).toEqual([
      fileURLToPath(engineModule(specifier) as URL).replaceAll("\\", "/"),
    ]);
  }
});

const repository = fileURLToPath(new URL("../../../", import.meta.url));

/** What `tsc -p <project>` says from the repository: nothing when it passed. */
async function typecheck(project: string): Promise<{ passed: boolean; output: string }> {
  try {
    await promisify(execFile)("pnpm", ["exec", "tsc", "-p", project], { cwd: repository });
    return { passed: true, output: "" };
  } catch (e) {
    const { stdout, stderr } = e as { stdout: string; stderr: string };
    return { passed: false, output: `${stdout}${stderr}` };
  }
}

test.each(["3d", "2d"])(
  "the %s Project Template, copied outside the repository, type-checks against the engine through the tsconfig the Editor writes for it",
  async (template) => {
    const project = await mkdtemp(join(tmpdir(), "icicle-template-types-"));
    onTestFinished(() => rm(project, { recursive: true, force: true }));
    await cp(join(repository, "templates", template), project, { recursive: true });
    await mkdir(join(project, ".icicle"));
    await writeFile(join(project, ".icicle", "tsconfig.json"), engineTsconfig());

    // No node_modules anywhere above the copy: the engine is found through the generated paths.
    expect(await typecheck(project)).toEqual({ passed: true, output: "" });

    const game = join(project, "src", "game.ts");
    const text = await readFile(game, "utf8");
    // One wrong line after the Game module, with a blank line between.
    await writeFile(game, `${text}\nconst speed: number = "fast";\n`);
    const line = text.split("\n").length + 1;
    const { passed, output } = await typecheck(project);
    expect(passed).toBe(false);
    // That line alone: tsc names the file by its path from the repository.
    expect(output.trim()).toMatch(
      new RegExp(`^[^\\n]*\\/game\\.ts\\(${line},7\\): error TS\\d+: [^\\n]*$`),
    );
  },
);
