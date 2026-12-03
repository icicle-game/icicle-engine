import { describe, expect, test } from "vitest";
import { bundledEngineExports, engineTsconfig } from "./engine-resolve.ts";

describe("bundledEngineExports & engineTsconfig", () => {
  test("returns an empty list when packages/ is absent (such as inside $bunfs)", () => {
    expect(bundledEngineExports(new URL("file:///nonexistent-icicle-root/"))).toEqual([]);
  });

  test("skips stray entries and non-string exports, and sorts longest specifier first", () => {
    const root = new URL("file:///engine/");
    const files: Record<string, string> = {
      "/engine/packages/core/package.json": JSON.stringify({
        exports: {
          ".": "./src/index.ts",
          "./protocol-client": "./src/protocol-client.ts",
          "./conditional": { import: "./src/cond.ts" },
        },
      }),
      "/engine/packages/types/package.json": JSON.stringify({
        exports: { ".": "./src/index.ts" },
      }),
    };
    const list = bundledEngineExports(root, {
      names: ["README.md", "types", "core", "broken"],
      read: (url) => {
        const content = files[url.pathname];
        if (content === undefined) throw new Error("ENOENT");
        return content;
      },
    });
    expect(list.map((e) => e.specifier)).toEqual([
      "@icicle-engine/core/protocol-client",
      "@icicle-engine/types",
      "@icicle-engine/core",
    ]);
    expect(list[0]?.path).toBe("/engine/packages/core/src/protocol-client.ts");
  });

  test("formats Windows drive-letter roots with forward slashes in engineTsconfig", () => {
    const root = new URL("file:///C:/engine/");
    const files: Record<string, string> = {
      "/C:/engine/packages/core/package.json": JSON.stringify({
        exports: { ".": "./src/index.ts" },
      }),
      "/C:/engine/tsconfig.base.json": JSON.stringify({
        compilerOptions: { strict: true },
      }),
    };
    const raw = engineTsconfig(
      root,
      (url) => {
        const content = files[url.pathname];
        if (content === undefined) throw new Error(`missing ${url.pathname}`);
        return content;
      },
      ["core"],
    );
    const parsed = JSON.parse(raw) as {
      compilerOptions: {
        strict: boolean;
        types: string[];
        paths: Record<string, string[]>;
      };
    };
    expect(parsed.compilerOptions.strict).toBe(true);
    expect(parsed.compilerOptions.types).toEqual(["C:/engine/node_modules/@webgpu/types"]);
    expect(parsed.compilerOptions.paths["@icicle-engine/core"]).toEqual([
      "C:/engine/packages/core/src/index.ts",
    ]);
  });
});
