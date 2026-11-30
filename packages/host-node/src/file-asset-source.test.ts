import { mkdir, mkdtemp, readdir, readFile, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { NotFoundError } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { fileAssetSource } from "./file-asset-source.ts";
import { nodeHost } from "./node-host.ts";

const tempRoot = () => mkdtemp(join(tmpdir(), "icicle-assets-"));

test("reads and writes files under its root", async () => {
  const root = await tempRoot();
  await writeFile(join(root, "a.txt"), "hello");
  const source = fileAssetSource({ id: "game.files", prefix: "", root: root });
  expect(source.prefix).toBe("");
  expect(new TextDecoder().decode(await source.read("a.txt"))).toBe("hello");

  await source.write?.("dir/b.bin", new Uint8Array([1, 2, 3]));
  expect([...(await readFile(join(root, "dir/b.bin")))]).toEqual([1, 2, 3]);
  expect([...(await source.read("dir/b.bin"))]).toEqual([1, 2, 3]);
});

test("does not watch its files, so a Headless run reloads nothing on its own", async () => {
  expect(
    fileAssetSource({ id: "game.files", prefix: "", root: await tempRoot() }).watch,
  ).toBeUndefined();
});

test("a missing file fails to read with a NotFoundError; one that cannot be read fails otherwise", async () => {
  const root = await tempRoot();
  await mkdir(join(root, "dir"));
  const source = fileAssetSource({ id: "game.files", prefix: "", root: root });
  const missing = await source.read("dir/missing.png").catch((e: unknown) => e);
  expect(missing).toBeInstanceOf(NotFoundError);
  expect(missing).toMatchObject({ message: 'No file "dir/missing.png".' });
  const unreadable = await source.read("dir").catch((e: unknown) => e);
  expect(unreadable).toMatchObject({ code: "EISDIR" });
  expect(unreadable).not.toBeInstanceOf(NotFoundError);
});

test("writes of one file at once leave one of them whole, never a mix, and no other file", async () => {
  const root = await tempRoot();
  const source = fileAssetSource({ id: "game.files", prefix: "", root: root });
  const long = new Uint8Array(4 << 20).fill(97);
  const short = new Uint8Array(1 << 20).fill(98);
  for (let i = 0; i < 4; i++) {
    await Promise.all([source.write?.("a.bin", long), source.write?.("a.bin", short)]);
    const file = await readFile(join(root, "a.bin"));
    expect(file.equals(long) || file.equals(short)).toBe(true);
  }
  expect(await source.list?.()).toEqual(["a.bin"]);
});

test("lists every file under its root sorted by forward-slash path", async () => {
  const root = await tempRoot();
  const source = fileAssetSource({ id: "game.files", prefix: "", root: root });
  await source.write?.("z.txt", new Uint8Array());
  await source.write?.("a.txt", new Uint8Array());
  await source.write?.("dir/sub/b.png", new Uint8Array());
  expect(await source.list?.()).toEqual(["a.txt", "dir/sub/b.png", "z.txt"]);
});

test("moves a file into new directories, removes the directories it leaves empty, and never replaces a file", async () => {
  const root = await tempRoot();
  const source = fileAssetSource({ id: "game.files", prefix: "", root: root });
  await source.write?.("models/kit/a.png", new Uint8Array([1]));
  await source.write?.("models/b.png", new Uint8Array([2]));
  await source.move?.("models/kit/a.png", "chars/new/a.png");
  expect([...(await readFile(join(root, "chars/new/a.png")))]).toEqual([1]);
  expect((await readdir(root)).sort()).toEqual(["chars", "models"]);
  expect(await readdir(join(root, "models"))).toEqual(["b.png"]);
  await source.move?.("models/b.png", "b.png");
  expect((await readdir(root)).sort()).toEqual(["b.png", "chars"]);

  await expect(source.move?.("b.png", "chars/new/a.png")).rejects.toThrow(
    '"chars/new/a.png" already exists.',
  );
  expect([...(await readFile(join(root, "b.png")))]).toEqual([2]);
  await expect(source.move?.("missing.png", "c.png")).rejects.toBeInstanceOf(NotFoundError);
});

test("removes a file and the directories it leaves empty, but never its root", async () => {
  const root = await tempRoot();
  const source = fileAssetSource({ id: "game.files", prefix: "", root: root });
  await source.write?.("models/kit/a.png", new Uint8Array([1]));
  await source.write?.("models/b.png", new Uint8Array([2]));
  await source.remove?.("models/kit/a.png");
  expect(await readdir(root)).toEqual(["models"]);
  expect(await readdir(join(root, "models"))).toEqual(["b.png"]);
  await source.remove?.("models/b.png");
  expect(await readdir(root)).toEqual([]);
  await expect(source.remove?.("models/b.png")).rejects.toBeInstanceOf(NotFoundError);
});

test.each(["../outside.txt", "dir/../../outside.txt", "/etc/passwd"])(
  "refuses %j, which is outside its root",
  async (path) => {
    const source = fileAssetSource({ id: "game.files", prefix: "", root: await tempRoot() });
    await expect(source.read(path)).rejects.toThrow(`"${path}" is outside the Asset Source root`);
    await expect(source.write?.(path, new Uint8Array())).rejects.toThrow("outside");
    await expect(source.move?.(path, "a.txt")).rejects.toThrow("outside");
    await expect(source.move?.("a.txt", path)).rejects.toThrow("outside");
    await expect(source.remove?.(path)).rejects.toThrow("outside");
  },
);

test("refuses a symlink inside its root that leads outside", async () => {
  const base = await tempRoot();
  const root = join(base, "root");
  const outside = join(base, "outside");
  await mkdir(root);
  await mkdir(outside);
  await writeFile(join(outside, "secret.txt"), "keep");
  await symlink(outside, join(root, "link"));

  const source = fileAssetSource({ id: "game.files", prefix: "", root: root });
  await expect(source.read("link/secret.txt")).rejects.toThrow("outside the Asset Source root");
  await expect(source.write?.("link/new.txt", new Uint8Array([1]))).rejects.toThrow("outside");
  await expect(source.remove?.("link/secret.txt")).rejects.toThrow("outside");
  expect(await readFile(join(outside, "secret.txt"), "utf8")).toBe("keep");
});

test("the Node Host's files are those under its root, which they cannot leave", async () => {
  const root = await tempRoot();
  const files = nodeHost({ root }).files;
  await files?.write(".icicle/editor/play.scene.toml", new TextEncoder().encode("{}"));
  expect(await readFile(join(root, ".icicle/editor/play.scene.toml"), "utf8")).toBe("{}");
  expect(new TextDecoder().decode(await files?.read(".icicle/editor/play.scene.toml"))).toBe("{}");
  expect(await files?.list(".icicle")).toEqual(["editor/play.scene.toml"]);
  expect(await files?.list("missing")).toEqual([]);
  await expect(files?.read("../outside.txt")).rejects.toThrow("outside");
  await expect(files?.list("..")).rejects.toThrow("outside");
});
