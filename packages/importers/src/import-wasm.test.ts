import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { expect, test } from "vitest";
import { bumps, sphere } from "./corpus.fixture.ts";
import { copyIn, withImportWasm } from "./import-wasm.ts";

const read = (path: string) => readFileSync(new URL(path, import.meta.url));
const wasm = read("../wasm/icicle-import.wasm");
const exportsOf = (bytes: Buffer<ArrayBuffer>) =>
  WebAssembly.Module.exports(new WebAssembly.Module(bytes)).map(({ name }) => name);

test("the checked-in wasm is the one scripts/build-wasm.sh builds, imports nothing and stays under 96 KB", () => {
  expect(createHash("sha256").update(wasm).digest("hex")).toBe(
    "7dc5640cd7b91be0ad76527c768ee44999d3d93a25ee312467ad8b28bab5f4a1",
  );
  expect(WebAssembly.Module.imports(new WebAssembly.Module(wasm))).toEqual([]);
  expect(wasm.length).toBeLessThan(96 * 1024);
});

test("only the wasm for the tests counts its work; it is of the same build", () => {
  const counted = read("../test/icicle-import-counted.wasm");
  expect(createHash("sha256").update(counted).digest("hex")).toBe(
    "401788ecce7fde5aaddebfe210ff74ff5515a57a02dcdca1622e10dc374c0378",
  );
  expect(exportsOf(counted).sort()).toEqual([...exportsOf(wasm), "work"].sort());
});

test("the license of libdeflate and the credit for jpeg-js's arithmetic ship with the wasm", () => {
  expect(`${read("../LICENSES/libdeflate-MIT.txt")}`).toContain("Eric Biggers");
  expect(`${read("../LICENSES/Apache-2.0.txt")}`).toContain("Apache License");
  expect(`${read("../NOTICE")}`).toContain("copyright 2011\nnotmasteryet");
});

test("calls share an instance until one grows it past 64 MB or fails", async () => {
  const use = (grow = 0) =>
    withImportWasm("It fails", (x) => {
      x.release(x.alloc(grow));
      return x.memory;
    });
  const first = await use();
  expect(await use()).toBe(first);
  expect(await use(80 * 1024 * 1024)).toBe(first);
  const second = await use();
  expect(second).not.toBe(first);
  await expect(use(0x7fffffff + 1)).rejects.toThrow(
    "It fails: it needs more memory than there is.",
  );
  expect(await use()).not.toBe(second);
});

test("a Mesh SDF takes at most 210 bytes per triangle, so 2 million take less than 500 MB", async () => {
  const mesh = sphere(500, 500, bumps);
  const triangles = mesh.indices.length / 3;
  const memory = await withImportWasm("It fails", (x) => {
    const [positions = 0, indices = 0, uvs = 0] = [mesh.positions, mesh.indices, mesh.uvs].map(
      (array) => copyIn(x, array),
    );
    const vertices = mesh.positions.length / 3;
    x.sdf_bake(positions, vertices, indices, triangles * 3, uvs, vertices, 4);
    return x.memory.buffer.byteLength;
  });
  expect(memory / triangles).toBeLessThan(210);
});
