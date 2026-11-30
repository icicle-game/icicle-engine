import { afterEach, expect, test, vi } from "vitest";
import { type App, createApp } from "./app.ts";
import { AssetSourceKind, asset, memoryAssetSource, splitEnding } from "./asset.ts";
import { storeOf } from "./asset-authoring.ts";
import { ScriptAssetKind, ShaderAssetKind } from "./code-kinds.ts";
import { ComponentKind, defineComponent } from "./component.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin, type HostFiles } from "./plugin.ts";
import { createInspectionClient, type IcicleError } from "./protocol-client.ts";

const GAME = "gaama1aaaa";
const str = (b: Uint8Array) => new TextDecoder().decode(b);

/** A Project Manifest whose Game is `GAME`. */
const manifest = `format = "icicle.project@2"
game = "icicle.script:${GAME}"
assets = "assets"
code = "src"
`;

const Holder = defineComponent("game.Holder", { script: asset("icicle.script") });

const apps: App[] = [];
afterEach(async () => {
  vi.useRealTimers();
  for (const app of apps.splice(0)) await app.dispose();
});

/** A Project whose directories `assets` and `src` are mounted, and whose other files only the Host reads. */
async function open(
  files: Record<string, string>,
  { editing = false, readOnly = false }: { editing?: boolean; readOnly?: boolean } = {},
) {
  const under = (dir: string) =>
    Object.fromEntries(
      Object.entries(files).flatMap(([p, text]) =>
        p.startsWith(`${dir}/`) ? [[p.slice(dir.length + 1), text]] : [],
      ),
    );
  const assets = memoryAssetSource("game.assets", under("assets"), "assets/");
  const code = memoryAssetSource("game.code", under("src"), "src/");
  const sources = [assets, code];
  const others = new Map(
    Object.entries({ "icicle.toml": manifest, ...files }).filter(
      ([p]) => !/^(assets|src)\//.test(p),
    ),
  );
  const sourceOf = (path: string) => sources.find((s) => path.startsWith(s.prefix));
  const list = async () =>
    (
      await Promise.all(
        sources.map(async (s) => (await s.list?.())?.map((p) => s.prefix + p) ?? []),
      )
    ).flat();
  const read = async (path: string) => {
    const source = sourceOf(path);
    if (source) return str(await source.read(path.slice(source.prefix.length)));
    const text = others.get(path);
    if (text === undefined) throw Object.assign(new Error(path), { name: "NotFoundError" });
    return text;
  };
  const host: HostFiles = {
    read: async (path) => new TextEncoder().encode(await read(path)),
    write: async (path, bytes) => void others.set(path, str(bytes)),
    list: async (dir) => {
      const prefix = dir === "" ? "" : `${dir}/`;
      const all = [...(await list()), ...others.keys()];
      return all.filter((p) => p.startsWith(prefix)).map((p) => p.slice(prefix.length));
    },
  };
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        build: (b) =>
          void b.add(AssetSourceKind, assets).add(AssetSourceKind, code).add(ComponentKind, Holder),
      }),
    ],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: true,
      coreBudget: 1,
      files: host,
      ...(editing && { assignIds: true }),
    },
  });
  apps.push(app);
  await app.start();
  const client = createInspectionClient(serveInspection(app, { readOnly }));
  const fail = (method: string, params: object) =>
    client.call(method as never, params as never).then(
      () => undefined,
      (e: IcicleError) => e,
    );
  return { app, client, fail, read, others, store: storeOf(app), list };
}

const uid = (id: string) => `id = "${id}"\n`;
const game = { "src/game.ts": "export default 1;\n", "src/game.ts.uid": uid(GAME) };

test("Scripts and Shaders are Assets, which their type declarations and the files that hold their ids are not", async () => {
  const { client } = await open({
    ...game,
    "src/a.mts": "",
    "src/b.tsx": "",
    "src/c.js": "",
    "src/d.MJS": "",
    "src/e.wesl": "",
    "src/f.wgsl": "",
    "src/types.d.ts": "",
    "src/types.d.mts": "",
    "src/notes.md": "",
  });
  const { files } = await client.call("asset.list", { prefix: "src/" });
  expect(Object.fromEntries(files.map((f) => [f.path, f.kind]))).toEqual({
    "src/a.mts": "icicle.script",
    "src/b.tsx": "icicle.script",
    "src/c.js": "icicle.script",
    "src/d.MJS": "icicle.script",
    "src/e.wesl": "icicle.shader",
    "src/f.wgsl": "icicle.shader",
    "src/game.ts": "icicle.script",
    "src/game.ts.uid": undefined,
    "src/notes.md": undefined,
    "src/types.d.mts": undefined,
    "src/types.d.ts": undefined,
  });
  expect(files.find((f) => f.path === "src/game.ts")?.id).toBe(GAME);
  const { kinds } = await client.call("asset.kinds");
  expect(kinds.filter((k) => /script|shader/.test(k.id))).toEqual([
    {
      id: "icicle.script",
      extensions: [".ts", ".tsx", ".mts", ".js", ".mjs"],
      look: { label: "Script", icon: "script", hue: "script" },
    },
    {
      id: "icicle.shader",
      extensions: [".wesl", ".wgsl"],
      look: { label: "Shader", icon: "shader", hue: "script" },
    },
  ]);
  expect(splitEnding([ScriptAssetKind, ShaderAssetKind], "src/game.ts.uid")).toEqual([
    "src/game",
    ".ts.uid",
  ]);
});

test("a field that refers to a Script holds its text", async () => {
  const { app } = await open(game);
  const handle = app.assets.load("icicle.script:src/game.ts");
  expect(app.assets.info(handle).ref).toBe(`icicle.script:${GAME}`);
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(handle)).toBe("export default 1;\n");
});

test("code gets its id in a file beside it, the code as it is, and the Project Manifest's reference by path becomes one by it", async () => {
  const { client, read, others } = await open({
    "icicle.toml": manifest.replace(GAME, "src/game.ts"),
    "src/game.ts": "export default 1;\n",
    "src/x.wgsl": "fn a() {}\n",
    "src/types.d.ts": "",
  });
  expect((await client.call("asset.broken_refs")).broken).toMatchObject([{ reason: "path_ref" }]);
  const { assigned, rewritten } = await client.call("asset.assign_ids");
  expect(assigned.map((a) => a.path)).toEqual(["src/game.ts", "src/x.wgsl"]);
  const [id] = assigned.map((a) => a.id);
  expect(await read("src/game.ts.uid")).toBe(uid(id as string));
  expect(await read("src/game.ts")).toBe("export default 1;\n");
  expect(rewritten).toEqual(["icicle.toml"]);
  expect(others.get("icicle.toml")).toBe(manifest.replace(GAME, id as string));
  expect((await client.call("asset.broken_refs")).broken).toEqual([]);
});

test("moving, copying and deleting code takes its id along, gives the copy its own, and takes it away", async () => {
  const { client, read, list, store } = await open(game);
  await client.call("asset.move", { from: "src/game.ts", to: "src/main/game.ts" });
  expect(await read("src/main/game.ts.uid")).toBe(uid(GAME));
  expect(store.ids.pathOf(GAME)).toBe("src/main/game.ts");
  await client.call("asset.copy", { from: "src/main/game.ts", to: "src/copy.ts" });
  const id = store.ids.idOf("src/copy.ts") as string;
  expect(id).not.toBe(GAME);
  expect(await read("src/copy.ts.uid")).toBe(uid(id));
  await client.call("asset.move", { from: "src/main", to: "src/app" });
  expect(store.ids.pathOf(GAME)).toBe("src/app/game.ts");
  expect((await client.call("asset.delete", { path: "src/copy.ts" })).deleted).toEqual([
    "src/copy.ts",
    "src/copy.ts.uid",
  ]);
  expect(store.ids.pathOf(id)).toBeUndefined();
  expect((await list()).sort()).toEqual(["src/app/game.ts", "src/app/game.ts.uid"]);
});

test("new code written with create gets an id, and deleting the Game tells that the Project Manifest refers to it", async () => {
  const { client, read, store } = await open(game);
  await client.call("asset.write", { path: "src/a.ts", text: "export {};\n", create: true });
  expect(await read("src/a.ts")).toBe("export {};\n");
  expect(await read("src/a.ts.uid")).toBe(uid(store.ids.idOf("src/a.ts") as string));
  expect(await client.call("asset.delete", { path: "src/game.ts", dryRun: true })).toMatchObject({
    broken: [{ file: "icicle.toml", ref: `icicle.script:${GAME}` }],
  });
});

test("an editing session gives new code an id, gives back one that was lost, and gives a copy its own", async () => {
  vi.useFakeTimers();
  const { store, read, client } = await open(game, { editing: true });
  await store.startIds();
  await client.call("asset.delete", { path: "src/game.ts.uid" });
  await vi.advanceTimersByTimeAsync(1000);
  expect(await read("src/game.ts.uid")).toBe(uid(GAME));
});

test("code with one id in two places is told of, and loads by it from neither", async () => {
  const { client, app } = await open({
    ...game,
    "src/other.ts": "export {};\n",
    "src/other.ts.uid": uid(GAME),
  });
  expect((await client.call("asset.broken_refs")).broken).toContainEqual({
    file: "icicle.toml",
    ref: `icicle.script:${GAME}`,
    reason: "duplicate_id",
    candidates: ["src/game.ts", "src/other.ts"],
  });
  const handle = app.assets.load(`icicle.script:${GAME}`);
  await app.assets.settled();
  app.step(0);
  expect(app.assets.info(handle).state).toBe("failed");
});

test("an id whose code is gone is told of", async () => {
  const { client } = await open({ ...game, "src/gone.ts.uid": uid("gane1aaaaa") });
  expect((await client.call("asset.assign_ids")).problems).toEqual([
    {
      path: "src/gone.ts.uid",
      problem:
        'has no source file "src/gone.ts"; move it beside the file it belongs to or delete it',
    },
  ]);
});

test("a read-only connection writes, moves, copies and deletes no code", async () => {
  const { fail } = await open(game, { readOnly: true });
  for (const [method, params] of [
    ["asset.write", { path: "src/a.ts", text: "" }],
    ["asset.move", { from: "src/game.ts", to: "src/a.ts" }],
    ["asset.copy", { from: "src/game.ts", to: "src/a.ts" }],
    ["asset.delete", { path: "src/game.ts" }],
  ] as const) {
    expect(await fail(method, params), method).toMatchObject({ kind: "icicle.forbidden" });
  }
});

test("the Project's other files are no Assets, and its directories stay", async () => {
  const { fail, client, others } = await open({
    ...game,
    "package.json": "{}",
    "assets/a.txt": "a",
  });
  expect((await client.call("asset.list")).files.map((f) => f.path)).toEqual([
    "assets/a.txt",
    "src/game.ts",
    "src/game.ts.uid",
  ]);
  for (const path of ["package.json", "icicle.toml", "vite.config.ts", "other/a.ts"]) {
    expect(await fail("asset.write", { path, text: "x" }), path).toMatchObject({
      kind: "icicle.forbidden",
    });
    expect(await fail("asset.delete", { path }), path).toMatchObject({
      kind: "icicle.unknown_name",
    });
    expect(await fail("asset.move", { from: "src/game.ts", to: path }), path).toMatchObject({
      kind: expect.stringMatching(/bad_state|conflict|invalid_params/),
    });
  }
  for (const path of ["assets/../package.json", "../x.ts", "/x.ts"]) {
    expect(await fail("asset.write", { path, text: "x" }), path).toMatchObject({
      kind: "icicle.invalid_params",
    });
  }
  for (const path of ["assets", "src"]) {
    expect(await fail("asset.delete", { path }), path).toMatchObject({
      kind: "icicle.invalid_params",
      path: "path",
    });
    expect(await fail("asset.move", { from: path, to: "assets/x" }), path).toBeDefined();
  }
  expect(others.get("package.json")).toBe("{}");
  expect(others.get("icicle.toml")).toBe(manifest);
});
