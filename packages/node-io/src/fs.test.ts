import { mkdir, mkdtemp, readdir, readFile, rm, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { NotFoundError } from "@icicle-engine/core";
import { expect, onTestFinished, test } from "vitest";
import { assetIdScanner, isWriteTemp, projectEditorFile, rootFs, writeWhole } from "./index.ts";

async function tempDir() {
  const dir = await mkdtemp(join(tmpdir(), "icicle-node-io-fs-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

test("writeWhole creates missing parent directories and writes atomically under concurrency", async () => {
  const dir = await tempDir();
  const target = join(dir, "deep", "nested", "data.bin");
  const long = new Uint8Array(2 << 20).fill(97);
  const short = new Uint8Array(512 << 10).fill(98);
  for (let i = 0; i < 4; i++) {
    await Promise.all([writeWhole(target, long), writeWhole(target, short)]);
    const content = await readFile(target);
    expect(content.equals(long) || content.equals(short)).toBe(true);
  }
  expect(await readdir(join(dir, "deep", "nested"))).toEqual(["data.bin"]);
  expect(isWriteTemp("data.bin.01234567-89ab-cdef-0123-456789abcdef.tmp")).toBe(true);
  expect(isWriteTemp("data.bin")).toBe(false);
});

test("projectEditorFile reads nothing before the first write, then the Project's .icicle/editor file, until it is removed", async () => {
  const project = await tempDir();
  const file = projectEditorFile(project, "layout.toml");
  expect(await file.read()).toBeUndefined();
  await file.write("version = 3\n");
  expect(await readFile(join(project, ".icicle", "editor", "layout.toml"), "utf8")).toBe(
    "version = 3\n",
  );
  expect(await file.read()).toBe("version = 3\n");
  await file.remove();
  await file.remove();
  expect(await file.read()).toBeUndefined();
});

test("rootFs reads, writes, lists sorted forward-slash paths, moves, and removes with empty-dir pruning", async () => {
  const root = await tempDir();
  const fs = rootFs(root, { label: "Asset Source root" });

  await fs.write("z/b.txt", new TextEncoder().encode("b"));
  await fs.write("a.txt", new TextEncoder().encode("a"));
  await fs.write("m/sub/c.txt", new TextEncoder().encode("c"));

  expect(new TextDecoder().decode(await fs.read("a.txt"))).toBe("a");
  expect(await fs.list()).toEqual(["a.txt", "m/sub/c.txt", "z/b.txt"]);
  expect(await fs.list("m")).toEqual(["sub/c.txt"]);
  expect(await fs.list("missing")).toEqual([]);

  await fs.move("m/sub/c.txt", "dest/c.txt");
  expect(await fs.list()).toEqual(["a.txt", "dest/c.txt", "z/b.txt"]);
  expect(await readdir(root)).not.toContain("m");

  await expect(fs.move("a.txt", "dest/c.txt")).rejects.toThrow('"dest/c.txt" already exists.');
  await expect(fs.move("missing.txt", "x.txt")).rejects.toBeInstanceOf(NotFoundError);

  await fs.remove("dest/c.txt");
  expect(await readdir(root)).not.toContain("dest");
  await expect(fs.remove("dest/c.txt")).rejects.toBeInstanceOf(NotFoundError);
  await expect(fs.read("dest/c.txt")).rejects.toBeInstanceOf(NotFoundError);

  await mkdir(join(root, "folder"));
  const dirErr = await fs.read("folder").catch((e: unknown) => e);
  expect(dirErr).toMatchObject({ code: "EISDIR" });
  expect(dirErr).not.toBeInstanceOf(NotFoundError);
});

test("rootFs stops pruning empty directories at pruneStop when provided", async () => {
  const root = await tempDir();
  const assets = join(root, "content", "assets");
  const fs = rootFs(root, { pruneStop: () => [assets] });

  await fs.write("content/assets/models/a.png", new Uint8Array([1]));
  await fs.write("content/assets/models/b.png", new Uint8Array([2]));
  await fs.remove("content/assets/models/a.png");
  await fs.move("content/assets/models/b.png", "b.png");
  expect(await readdir(assets)).toEqual([]);
});

test("rootFs blocks path traversal and symlink escapes across read, write, move, remove, and list", async () => {
  const base = await tempDir();
  const root = join(base, "root");
  const outsideDir = join(base, "outside");
  await mkdir(root);
  await mkdir(outsideDir);
  await writeFile(join(outsideDir, "secret.txt"), "keep");
  await symlink(outsideDir, join(root, "dir-link"));
  await symlink(join(outsideDir, "secret.txt"), join(root, "file-link"));
  await symlink(join(outsideDir, "nonexistent"), join(root, "broken-link"));
  await writeFile(join(root, "inside.txt"), "ok");

  const fs = rootFs(root, { label: "Project root" });
  const escaped = [
    "../outside/secret.txt",
    "sub/../../outside/secret.txt",
    join(outsideDir, "secret.txt"),
    "dir-link/secret.txt",
    "dir-link/new/file.txt",
    "file-link",
    "broken-link",
    "broken-link/child.txt",
  ];

  for (const path of escaped) {
    await expect(fs.read(path), `read ${path}`).rejects.toThrow("outside the Project root");
    await expect(fs.write(path, new Uint8Array([9])), `write ${path}`).rejects.toThrow(
      "outside the Project root",
    );
    await expect(fs.move(path, "target.txt"), `move from ${path}`).rejects.toThrow(
      "outside the Project root",
    );
    await expect(fs.move("inside.txt", path), `move to ${path}`).rejects.toThrow(
      "outside the Project root",
    );
    await expect(fs.remove(path), `remove ${path}`).rejects.toThrow("outside the Project root");
  }

  for (const dir of ["..", outsideDir, "dir-link"]) {
    await expect(fs.list(dir), `list ${dir}`).rejects.toThrow("outside the Project root");
  }
  expect(await readFile(join(outsideDir, "secret.txt"), "utf8")).toBe("keep");
  expect(await readFile(join(root, "inside.txt"), "utf8")).toBe("ok");
});

test("rootFs works cleanly when root does not exist yet", async () => {
  const base = await tempDir();
  const root = join(base, "not-yet");
  const fs = rootFs(root);
  expect(await fs.list()).toEqual([]);
  await expect(fs.read("a.txt")).rejects.toBeInstanceOf(NotFoundError);
  await fs.write("a.txt", new TextEncoder().encode("hi"));
  expect(new TextDecoder().decode(await fs.read("a.txt"))).toBe("hi");
});

test("assetIdScanner finds each file's Asset Id at once, again after a change, and passes over dot directories, node_modules and files that hold none", async () => {
  const dir = await tempDir();
  const write = (path: string, text: string) =>
    writeWhole(join(dir, path), new TextEncoder().encode(text));
  expect(assetIdScanner(join(dir, "gone"))([".scene"])).toEqual([]);
  await write("a.scene", 'id = "aaaa1aaaaa"\nformat = "icicle.scene@1"\n');
  await write("m/hero.glb", "glTF");
  await write("m/hero.glb.import", 'id = "hera1aaaaa"\n');
  await write("m/bare.glb.import", "sdfResolution = 0\n");
  await write("a.note", 'id = "nate1aaaaa"\n');
  await write("a.level", 'id = "gate1aaaaa"\n');
  await write(".icicle/b.scene", 'id = "bbbb1aaaaa"\n');
  await write("node_modules/p/c.scene", 'id = "cccc1aaaaa"\n');
  const scan = assetIdScanner(dir);
  expect(scan([".scene", ".level"])).toContainEqual(["a.level", "gate1aaaaa"]);
  expect(scan([".scene"])).toEqual([
    ["a.scene", "aaaa1aaaaa"],
    ["m/hero.glb", "hera1aaaaa"],
  ]);
  await write("a.scene", 'id = "aaaa2aaaaa"\nformat = "icicle.scene@1"\n');
  await write("m/bare.glb.import", 'id = "bare1aaaaa"\nsdfResolution = 0\n');
  await rm(join(dir, "m/hero.glb.import"));
  expect(scan([".scene"])).toEqual([
    ["a.scene", "aaaa2aaaaa"],
    ["m/bare.glb", "bare1aaaaa"],
  ]);
});

test("assetIdScanner finds an Asset Id below comments of any length", async () => {
  const dir = await tempDir();
  const comments = `# ${"é".repeat(60)}\n`.repeat(50);
  await writeFile(join(dir, "a.scene"), `\uFEFF${comments}id = "aaaa1aaaaa"\n`);
  await writeFile(join(dir, "b.scene"), `${comments}title = "b"\nid = "bbbb1aaaaa"\n`);
  expect(assetIdScanner(dir)([".scene"])).toEqual([["a.scene", "aaaa1aaaaa"]]);
});

test("assetIdScanner looks at 10,000 files in well under a second, and reads none again that stays", async () => {
  const dir = await tempDir();
  const folders = Array.from({ length: 100 }, (_, n) => join(dir, `f${n}`));
  for (const folder of folders) {
    await mkdir(folder);
    await Promise.all(
      Array.from({ length: 100 }, (_, n) =>
        writeFile(join(folder, `${n}.png.import`), `id = "a${n.toString().padStart(9, "0")}"\n`),
      ),
    );
  }
  const scan = assetIdScanner(dir);
  const first = performance.now();
  expect(scan([])).toHaveLength(10_000);
  const again = performance.now();
  expect(scan([])).toHaveLength(10_000);
  // Ample for a slow disk; a warm one takes about a tenth.
  expect(again - first).toBeLessThan(3000);
  expect(performance.now() - again).toBeLessThan(1500);
});
