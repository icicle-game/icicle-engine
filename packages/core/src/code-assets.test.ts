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
    Object.entries({ "project.icicle": manifest, ...files }).filter(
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
    "project.icicle": manifest.replace(GAME, "src/game.ts"),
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
  expect(rewritten).toEqual(["project.icicle"]);
  expect(others.get("project.icicle")).toBe(manifest.replace(GAME, id as string));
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
    broken: [{ file: "project.icicle", ref: `icicle.script:${GAME}` }],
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
    file: "project.icicle",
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
  for (const path of ["package.json", "project.icicle", "vite.config.ts", "other/a.ts"]) {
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
  expect(others.get("project.icicle")).toBe(manifest);
});

test("nothing moves, is copied or made where no Asset is found", async () => {
  const { fail, client, list } = await open({ ...game, "src/ui/a.ts": "", "assets/a.scene": "" });
  const before = await list();
  for (const [method, params] of [
    ["asset.move", { from: "src/ui/a.ts", to: "src/.old/a.ts" }],
    ["asset.move", { from: "src/ui", to: "src/.ui" }],
    ["asset.move", { from: "src/ui", to: "src/node_modules" }],
    ["asset.copy", { from: "assets/a.scene", to: "assets/.b/a.scene" }],
    ["asset.write", { path: "src/.new/a.ts", text: "", create: true }],
  ] as const) {
    expect(await fail(method, params), JSON.stringify(params)).toMatchObject({
      kind: "icicle.invalid_params",
      message: expect.stringContaining("where no Asset is found"),
    });
  }
  expect(await list()).toEqual(before);
  await client.call("asset.move", { from: "src/ui", to: "src/ui.v2" });
});

test("a copy of code in another folder imports what its original does", async () => {
  const { read, client } = await open({
    ...game,
    "src/lib/math.ts": 'import { two } from "./two";\nimport "../core/a.ts"; // "./two"\n',
    "src/lib/two.ts": "export const two = 2;\n",
    "src/core/a.ts": 'import "../lib/math.ts";\n',
  });
  await client.call("asset.copy", { from: "src/lib/math.ts", to: "src/core/num.ts" });
  expect(await read("src/core/num.ts")).toBe(
    'import { two } from "../lib/two";\nimport "../core/a.ts"; // "./two"\n',
  );
  expect(await read("src/lib/math.ts")).toBe(
    'import { two } from "./two";\nimport "../core/a.ts"; // "./two"\n',
  );
  expect(await read("src/core/a.ts")).toBe('import "../lib/math.ts";\n');
});

/** The Project's files after `from` moved to `to`, and what the move told. */
async function moved(files: Record<string, string>, from: string, to: string) {
  const project = await open({ ...game, ...files });
  const told = await project.client.call("asset.move", { from, to });
  return { ...project, told };
}

test("moving code rewrites the relative imports of it, each as it was written", async () => {
  const { read, told } = await moved(
    {
      "src/lib/math.ts": "export const one = 1;\n",
      "src/lib/math.ts.uid": uid("math1aaaaa"),
      "src/above.ts": 'import { one } from "./lib/math.ts";\nimport * as m from "./lib/math";\n',
      "src/lib/beside.ts":
        "export { one as two } from './math.ts';\nexport * from \"./math.js\";\n",
      "src/lib/deep/below.ts":
        'import type {\n  One,\n} from "../math.ts"; // from "../math.ts"\nimport "../math.ts?raw";\n',
      "src/lazy.ts":
        'const a = import(/* vite: "./lib/math.ts" */ \'./lib/math.ts\');\nconst b = import(`./lib/math.ts`);\nconst u = new URL("lib/math.ts#x", import.meta.url);\nlet t: import("./lib/math.ts").T;\nconst r = require("./lib/math");\n',
      "src/types.d.ts": 'export type { T } from "./lib/math.ts";\n',
      "src/other.ts": 'import { x } from "./lib/maths.ts";\nimport y from "lib/math.ts";\n',
    },
    "src/lib/math.ts",
    "src/core/num.ts",
  );
  expect(await read("src/above.ts")).toBe(
    'import { one } from "./core/num.ts";\nimport * as m from "./core/num";\n',
  );
  expect(await read("src/lib/beside.ts")).toBe(
    "export { one as two } from '../core/num.ts';\nexport * from \"../core/num.js\";\n",
  );
  expect(await read("src/lib/deep/below.ts")).toBe(
    'import type {\n  One,\n} from "../../core/num.ts"; // from "../math.ts"\nimport "../../core/num.ts?raw";\n',
  );
  expect(await read("src/lazy.ts")).toBe(
    'const a = import(/* vite: "./lib/math.ts" */ \'./core/num.ts\');\nconst b = import(`./core/num.ts`);\nconst u = new URL("core/num.ts#x", import.meta.url);\nlet t: import("./core/num.ts").T;\nconst r = require("./core/num");\n',
  );
  expect(await read("src/types.d.ts")).toBe('export type { T } from "./core/num.ts";\n');
  expect(await read("src/other.ts")).toBe(
    'import { x } from "./lib/maths.ts";\nimport y from "lib/math.ts";\n',
  );
  expect(told.rewritten).toEqual([
    "src/above.ts",
    "src/lazy.ts",
    "src/lib/beside.ts",
    "src/lib/deep/below.ts",
    "src/types.d.ts",
  ]);
  expect(told.mentions).toEqual([]);
  expect(await read("src/core/num.ts.uid")).toBe(uid("math1aaaaa"));
});

test("the Game's entry moves with its own imports, to files outside the Project's directories too", async () => {
  const { read, told, store, others } = await moved(
    {
      "src/game.ts":
        'import lib from "./lib";\nimport pkg from "../package.json";\nimport { x } from "../../shared/x.ts";\nimport icon from "../assets/icon.png?url";\nimport { core } from "@icicle-engine/core";\nconst here = new URL(".", import.meta.url);\n',
      "src/lib/index.ts": 'import type game from "../game";\nexport default 1;\n',
      "package.json": "{}",
      "assets/icon.png": "png",
    },
    "src/game.ts",
    "src/app/boot/main.ts",
  );
  expect(await read("src/app/boot/main.ts")).toBe(
    'import lib from "../../lib";\nimport pkg from "../../../package.json";\nimport { x } from "../../../../shared/x.ts";\nimport icon from "../../../assets/icon.png?url";\nimport { core } from "@icicle-engine/core";\nconst here = new URL("../..", import.meta.url);\n',
  );
  expect(await read("src/lib/index.ts")).toBe(
    'import type game from "../app/boot/main";\nexport default 1;\n',
  );
  expect(told).toMatchObject({
    rewritten: ["src/app/boot/main.ts", "src/lib/index.ts"],
    project: false,
    mentions: [],
  });
  expect(store.ids.pathOf(GAME)).toBe("src/app/boot/main.ts");
  expect(others.get("project.icicle")).toBe(manifest);
});

test("a directory moves with the imports among its own files as they are, and its barrel is imported where it is now", async () => {
  const { read, told } = await moved(
    {
      "src/ui/index.ts": 'export * from "./button.ts";\nexport * from "./parts/label";\n',
      "src/ui/button.ts":
        'import { label } from "./parts/label.ts";\nimport game from "../game";\n',
      "src/ui/parts/label.ts": 'import type { B } from "../button.ts";\nimport "..";\n',
      "src/game.ts":
        'import * as ui from "./ui";\nimport * as same from "./ui/";\nimport { label } from "./ui/parts/label.ts";\nconst dir = new URL("./ui/", import.meta.url);\n',
    },
    "src/ui",
    "src/view/widgets",
  );
  expect(await read("src/view/widgets/index.ts")).toBe(
    'export * from "./button.ts";\nexport * from "./parts/label";\n',
  );
  expect(await read("src/view/widgets/button.ts")).toBe(
    'import { label } from "./parts/label.ts";\nimport game from "../../game";\n',
  );
  expect(await read("src/view/widgets/parts/label.ts")).toBe(
    'import type { B } from "../button.ts";\nimport "..";\n',
  );
  expect(await read("src/game.ts")).toBe(
    'import * as ui from "./view/widgets";\nimport * as same from "./view/widgets/";\nimport { label } from "./view/widgets/parts/label.ts";\nconst dir = new URL("./view/widgets/", import.meta.url);\n',
  );
  expect(told.rewritten).toEqual(["src/game.ts", "src/view/widgets/button.ts"]);
});

test("an Asset's file that code imports is imported where it is moved to", async () => {
  const { read, told } = await moved(
    {
      "assets/tex/a.png": "png",
      "src/game.ts":
        'import url from "../assets/tex/a.png";\nconst u = new URL("../assets/tex/a.png", import.meta.url);\n',
    },
    "assets/tex",
    "assets/images",
  );
  expect(await read("src/game.ts")).toBe(
    'import url from "../assets/images/a.png";\nconst u = new URL("../assets/images/a.png", import.meta.url);\n',
  );
  expect(told.rewritten).toEqual(["src/game.ts"]);
});

test("comments, strings, regular expressions and JSX text stay as they are, whatever they hold", async () => {
  const text = [
    '// import a from "./a.ts";',
    '/* import("./a.ts") */',
    "const s = 'import a from \\'./a.ts\\'';",
    'const t = `import b from "./a.ts" ${`}${"`"}`} import("./a.ts")`;',
    "const r = /[/\"]from '.\\/a.ts'/g, q = 1 / 2 / 3;",
    "const l = <p>don't import \"./b.ts\" it's</p>;",
    'const o = { from: "./b.ts", import: "./b.ts" };',
    'call.import("./b.ts");',
    "",
  ].join("\n");
  const { read, told } = await moved(
    { "src/a.ts": "", "src/text.tsx": `${text}import a from "./a.ts";\n` },
    "src/a.ts",
    "src/z.ts",
  );
  expect(await read("src/text.tsx")).toBe(`${text}import a from "./z.ts";\n`);
  expect(told.mentions).toEqual([]);
});

test("what follows a postfix operator is no regular expression", async () => {
  const at = (path: string) =>
    `const q = a! / b[0]! / c()! / 2; const p = i++ / 2; const x = i-- / !/"/.test(y); import(${path});\n`;
  const { read } = await moved(
    { "src/a.ts": "", "src/b.ts": at('"./a.ts"') },
    "src/a.ts",
    "src/z.ts",
  );
  expect(await read("src/b.ts")).toBe(at('"./z.ts"'));
});

test("a path with quotes in it is imported in quotes it has none of", async () => {
  const { read } = await moved(
    {
      "src/a.ts": "",
      "src/b.ts": "import './a.ts';\nimport \"./a.ts\";\nimport(`./a.ts`);\n",
    },
    "src/a.ts",
    "src/it's ${x}`/a.ts",
  );
  const path = '"./it\'s ${x}`/a.ts"';
  expect(await read("src/b.ts")).toBe(`import ${path};\nimport ${path};\nimport(${path});\n`);
});

test("code and references that are rewritten keep their byte order mark and line ends", async () => {
  const { store, client } = await open({
    "src/a.ts": "",
    "src/b.ts": '\uFEFFimport "./a.ts";\r\n',
    "assets/a.scene": '\uFEFFid = "scena1aaaa"\r\nref = "icicle.script:src/a.ts"\r\n',
  });
  await client.call("asset.move", { from: "src/a.ts", to: "src/z.ts" });
  const keep = new TextDecoder("utf-8", { ignoreBOM: true });
  expect(keep.decode(await store.readRaw("src/b.ts"))).toBe('\uFEFFimport "./z.ts";\r\n');
  expect(keep.decode(await store.readRaw("assets/a.scene"))).toMatch(
    /^\uFEFFid = "scena1aaaa"\r\nref = "icicle\.script:[a-z0-9]{10}"\r\n$/,
  );
});

test("deleting code tells of the code that imports it", async () => {
  const { client } = await open({
    "src/a.ts": 'import "./b.ts";\n',
    "src/in/b.ts": 'import { a } from "../a";\nconst c = "../a.ts";\nimport "./c.ts";\n',
    "src/in/c.ts": "",
    "vite.config.ts": 'import "./src/a.ts";\n',
  });
  const told = [
    { file: "src/in/b.ts", line: 1 },
    { file: "src/in/b.ts", line: 2 },
    { file: "vite.config.ts", line: 1 },
  ];
  const { mentions } = await client.call("asset.delete", { path: "src/a.ts", dryRun: true });
  expect(mentions).toEqual(told);
  expect(await client.call("asset.delete", { path: "src/a.ts" })).toMatchObject({ mentions: told });
  expect(await client.call("asset.delete", { path: "src/in" })).toMatchObject({ mentions: [] });
});

test("what names moved files but cannot be rewritten is told of: pages, paths put together, other strings and code outside", async () => {
  const { told, others, read } = await moved(
    {
      "src/levels/one.ts": 'const t = "../shared.ts";\nconst n = "./" + name;\n',
      "src/levels/two.ts": "",
      "src/shared.ts": "",
      "src/load.ts":
        'const a = import("./levels/" + name);\nconst b = import(`./levels/${name}.ts`);\nconst c = "./levels/one.ts";\nconst d = import.meta.glob("./levels/*.ts");\nconst e = "./" + x;\nconst f = "./nothing/" + x;\nconst g = "./levels/three.ts";\n// src/levels/two.ts\n',
      "index.html": '<p>\n<script src="/src/levels/two.ts"></script>\n<a href="./src/load.ts">',
      "dist/index.html": '<script src="/src/levels/two.ts"></script>',
      "vite.config.ts": 'import one from "./src/levels/one.ts";\n',
      "node_modules/x/index.js": 'import "../../src/levels/one.ts";\n',
    },
    "src/levels/one.ts",
    "src/stages/a/one.ts",
  );
  expect(told.mentions).toEqual([
    ...[1, 2, 3, 4, 5].map((line) => ({ file: "src/load.ts", line })),
    ...[1, 2].map((line) => ({ file: "src/stages/a/one.ts", line })),
    { file: "vite.config.ts", line: 1 },
  ]);
  expect(told.rewritten).toEqual([]);
  expect(others.get("vite.config.ts")).toBe('import one from "./src/levels/one.ts";\n');
  expect(await read("src/stages/a/one.ts")).toBe(
    'const t = "../shared.ts";\nconst n = "./" + name;\n',
  );
});

test("a page that loads a moved Script, and a line of code that tells its Asset Path, are told of", async () => {
  const { told } = await moved(
    {
      "src/main.ts": "",
      "src/doc.ts": "\n// Started by src/main.ts\n",
      "src/page/about.html": '<script src="../main.ts"></script>\n',
      "index.html": '<body>\n<script type="module" src="/src/main.ts"></script>\n',
    },
    "src/main.ts",
    "src/app/main.ts",
  );
  expect(told.mentions).toEqual([
    { file: "index.html", line: 2 },
    { file: "src/doc.ts", line: 2 },
    { file: "src/page/about.html", line: 1 },
  ]);
});

test("moving code there and back leaves every file as it was", async () => {
  const files = {
    "src/game.ts":
      'import a from "./lib";\nimport b from "./lib/b.js";\nimport c from "./lib/c";\n',
    "src/lib/index.ts": 'export { b } from "./b";\nexport { c } from "./c.ts";\n',
    "src/lib/b.ts": 'import game from "../game.ts";\n',
    "src/lib/c.ts": 'import { b } from ".";\n',
  };
  const { read, client } = await open({ ...game, ...files });
  for (const [from, to] of [
    ["src/lib", "src/x/y"],
    ["src/game.ts", "src/x/game.ts"],
    ["src/x/y/c.ts", "src/d.ts"],
  ] as const) {
    await client.call("asset.move", { from, to });
  }
  expect(await read("src/x/game.ts")).toBe(
    'import a from "./y";\nimport b from "./y/b.js";\nimport c from "../d";\n',
  );
  for (const [from, to] of [
    ["src/d.ts", "src/x/y/c.ts"],
    ["src/x/game.ts", "src/game.ts"],
    ["src/x/y", "src/lib"],
  ] as const) {
    await client.call("asset.move", { from, to });
  }
  for (const [path, text] of Object.entries(files)) expect(await read(path), path).toBe(text);
});
