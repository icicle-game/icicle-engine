import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { expect, test } from "vitest";
import { ecsSource, ecsWasm } from "../packages/core/src/ecs-wasm.ts";
import { A, H, LISTS, TRANSITIONS } from "../packages/core/src/kernels.ts";

test("the WebAssembly is built from the C++ beside it, stays under 24 KB and imports its memory alone", () => {
  const source = readFileSync(new URL("../packages/core/native/ecs.cpp", import.meta.url));
  expect(createHash("sha256").update(source).digest("hex")).toBe(ecsSource);
  const bytes = Buffer.from(ecsWasm, "base64");
  // Another when the compiler or its flags are.
  expect(createHash("sha256").update(bytes).digest("hex")).toBe(
    "876fe617e54601e08a28632d3e9d587fadc0e89dd48e873117363a3811feca2e",
  );
  expect(bytes.length).toBeLessThan(24 * 1024);
  const imports = WebAssembly.Module.imports(new WebAssembly.Module(bytes));
  expect(imports.map((i) => `${i.module}.${i.name}`)).toEqual(["env.memory"]);
});

test("the WebAssembly has no data of its own, which would be where a World's tables are, and runs nothing by itself", () => {
  const bytes = Buffer.from(ecsWasm, "base64");
  const sections: number[] = [];
  for (let at = 8; at < bytes.length; ) {
    sections.push(bytes[at++] as number);
    let size = 0;
    for (let shift = 0; ; shift += 7) {
      const byte = bytes[at++] as number;
      size |= (byte & 127) << shift;
      if (byte < 128) break;
    }
    at += size;
  }
  const [START, DATA] = [8, 11];
  expect(sections).not.toContain(START);
  expect(sections).not.toContain(DATA);
});

test("the structs of native/ecs.cpp have their words where TypeScript has them", () => {
  const source = readFileSync(new URL("../packages/core/native/ecs.cpp", import.meta.url), "utf8");
  /** The word each field is at. */
  const fields = (name: string) => {
    const body = new RegExp(`^struct ${name} \\{\\n(.*?)^\\};`, "ms").exec(source)?.[1] ?? "";
    const found: Record<string, number> = {};
    let at = 0;
    for (const line of body.replace(/\/\/.*$/gm, "").split(";")) {
      const declared = /^\s*(?:u32|P<.*>)\s+(.+)$/s.exec(line)?.[1];
      for (const field of declared?.split(",") ?? []) {
        const [, id, count] = /(\w+)(?:\[(\d+)\])?/.exec(field) as unknown as [
          string,
          string,
          string?,
        ];
        found[id] = at;
        at += Number(count ?? 1);
      }
    }
    return found;
  };
  const { words, ...header } = H;
  expect(fields("Header")).toMatchObject(header);
  expect(Object.keys(fields("Header")).length).toBeLessThan(words);
  expect(fields("Archetype")).toMatchObject(A);
  const number = (name: string) => Number(new RegExp(`\\b${name} = (\\d+)`).exec(source)?.[1]);
  expect([number("LISTS"), number("TRANSITIONS")]).toEqual([LISTS, TRANSITIONS]);
});
