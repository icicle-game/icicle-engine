import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { expect, test } from "vitest";
import { ecsSource, ecsWasm } from "../packages/core/src/ecs-wasm.ts";

test("the WebAssembly is built from the C++ beside it, stays under 24 KB and imports its memory alone", () => {
  const source = readFileSync(new URL("../packages/core/native/ecs.cpp", import.meta.url));
  expect(createHash("sha256").update(source).digest("hex")).toBe(ecsSource);
  const bytes = Buffer.from(ecsWasm, "base64");
  expect(bytes.length).toBeLessThan(24 * 1024);
  const imports = WebAssembly.Module.imports(new WebAssembly.Module(bytes));
  expect(imports.map((i) => `${i.module}.${i.name}`)).toEqual(["env.memory"]);
});
