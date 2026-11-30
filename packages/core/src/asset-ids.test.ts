import type { Optional } from "@icicle-engine/types";
import { afterEach, expect, test, vi } from "vitest";
import { type App, createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  type AssetSource,
  AssetSourceKind,
  asset,
  memoryAssetSource,
  parseAsset,
} from "./asset.ts";
import { storeOf } from "./asset-authoring.ts";
import { isAssetId } from "./asset-id.ts";
import { ComponentKind, defineComponent, type JsonObject } from "./component.ts";
import { type Importer, ImporterKind } from "./importer.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin, type HostFiles } from "./plugin.ts";
import { createInspectionClient, type IcicleError } from "./protocol-client.ts";
import { worldHash } from "./scene.ts";
import { schema } from "./schema.ts";
import { tomlText } from "./toml.ts";

const utf8 = (s: string) => new TextEncoder().encode(s);
const str = (b: Uint8Array) => new TextDecoder().decode(b);

/** An authored kind of `.game.note.toml` files, whose `uses` refer to other Assets. */
const note: AssetKind<JsonObject> = {
  id: "game.note",
  extensions: [".game.note.toml"],
  decode(bytes, ctx) {
    const json = parseAsset(".game.note.toml", ctx.path, bytes) as JsonObject;
    for (const ref of (json.uses ?? []) as string[]) ctx.load(ref);
    return json;
  },
  inline: (data) => data,
  author: (json) => utf8(tomlText(json as JsonObject)),
};
const text: AssetKind<string> = { id: "game.text", decode: str };

/** A `.pack` file is a model: its lines, by number, and `at`, the path it was imported at. */
const pack: Importer<{ upper: boolean }> = {
  id: "game.pack",
  version: 1,
  extensions: [".pack"],
  produces: ["game.text"],
  settings: schema.object({ upper: schema.boolean() }),
  defaults: { upper: false },
  async import(ctx) {
    const s = str(await ctx.read(ctx.path));
    return {
      "mesh/a": utf8(ctx.settings.upper ? s.toUpperCase() : s),
      at: utf8(ctx.path),
      settings: utf8(JSON.stringify(ctx.settings)),
    };
  },
};
const Holder = defineComponent("game.Holder", {
  text: asset("game.text"),
  note: asset("game.note"),
});

const hostFiles = (held: Map<string, string>): HostFiles => ({
  read: async (path) => {
    const file = held.get(path);
    if (file === undefined) throw Object.assign(new Error(path), { name: "NotFoundError" });
    return utf8(file);
  },
  write: async (path, bytes) => void held.set(path, str(bytes)),
  list: async (dir) =>
    [...held.keys()]
      .filter((p) => dir === "" || p.startsWith(`${dir}/`))
      .map((p) => (dir === "" ? p : p.slice(dir.length + 1))),
});

const apps: App[] = [];
afterEach(async () => {
  vi.useRealTimers();
  for (const app of apps.splice(0)) await app.dispose();
});

interface Options {
  /** Whether the App is an editing session. */
  readonly editing?: boolean;
  /** Whether the Asset Source tells of changes, as `change` makes them. */
  readonly watch?: boolean;
  readonly project?: Map<string, string>;
  /** The Asset Source's files, shared by Apps of one Project. */
  readonly memory?: AssetSource;
}

async function open(
  files: Record<string, string>,
  { editing = false, watch = false, project = new Map(), memory }: Options = {},
) {
  const held = memory ?? memoryAssetSource("game.files", files);
  const listeners = new Set<(paths: readonly string[]) => void>();
  let reads = 0;
  const opened = watch ? [...(held.ids?.() ?? [])] : [];
  const source: AssetSource = {
    ...held,
    read: (path) => {
      reads++;
      return held.read(path);
    },
    ...(watch && {
      // What the Project opened with; `watch` tells of the rest.
      ids: () => opened,
      watch(onChange) {
        listeners.add(onChange);
        return () => void listeners.delete(onChange);
      },
    }),
  };
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        build: (b) =>
          void b
            .add(AssetSourceKind, source)
            .add(AssetKindKind, text)
            .add(AssetKindKind, note)
            .add(ComponentKind, Holder)
            .add(ImporterKind, pack),
      }),
    ],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: true,
      coreBudget: 1,
      files: hostFiles(project),
      assignIds: editing,
    },
  });
  apps.push(app);
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const read = async (path: string) => held.read(path).then(str, (): Optional<string> => undefined);
  const settle = async () => {
    await app.assets.settled();
    app.step(0);
  };
  return {
    app,
    client,
    held,
    read,
    settle,
    store: storeOf(app),
    reads: () => reads,
    tell: (...paths: string[]) => {
      for (const l of listeners) l(paths);
    },
    write: (path: string, s: string) => held.write?.(path, utf8(s)) as Promise<void>,
    rm: (path: string) => held.remove?.(path) as Promise<void>,
    mv: (from: string, to: string) => held.move?.(from, to) as Promise<void>,
    warnings: () =>
      app.log
        .read({})
        .records.filter((r) => r.level === "warn")
        .map((r) => r.msg),
    snapshot: async () =>
      Object.fromEntries(
        await Promise.all(
          ((await held.list?.()) ?? []).sort().map(async (p) => [p, str(await held.read(p))]),
        ),
      ) as Record<string, string>,
    fail: (method: string, params: object) =>
      client.call(method as never, params as never).catch((e: IcicleError) => e),
  };
}

const X = "x111111111";
const Y = "y222222222";
const Z = "z333333333";
const base = {
  "a.game.note.toml": `id = "${X}"\ntitle = "a"\n`,
  "models/hero.pack": "hero",
  "models/hero.pack.import.toml": `id = "${Y}"\n`,
};

test("a reference by path and by id are one Asset, one Handle, known by its id", async () => {
  const { app, client, settle } = await open(base);
  const byPath = app.assets.load("game.text:models/./hero.pack#mesh/a");
  const byId = app.assets.load(`game.text:${Y}#mesh/a`);
  expect(byPath).toBe(byId);
  await settle();
  expect(
    await client.call("asset.info", { ref: "game.text:models/hero.pack#mesh/a" }),
  ).toMatchObject({
    ref: `game.text:${Y}#mesh/a`,
    path: "models/hero.pack#mesh/a",
    id: Y,
    state: "ready",
  });
  expect(app.assets.get(byId)).toBe("hero");
});

test("the Asset Kind and the Importer never see the id line, and every other line keeps its number", async () => {
  const { app, client, settle, fail, write } = await open(base);
  const n = app.assets.load(`game.note:${X}`);
  const settings = app.assets.load(`game.text:${Y}#settings`);
  await settle();
  expect(app.assets.get(n)).toEqual({ title: "a" });
  expect(app.assets.get(settings)).toBe('{"upper":false}');
  expect((await client.call("asset.read", { path: "a.game.note.toml" })).json).toEqual({
    title: "a",
  });
  await write("a.game.note.toml", `id = "${X}"\ntitle = \n`);
  expect(await fail("asset.read", { path: X })).toMatchObject({ message: /line 2/ });
});

test("an import is the same with an Import Settings file of only an id as without one", async () => {
  const key = async (files: Record<string, string>) => {
    const { store } = await open(files);
    return (await store.importFile("hero.pack"))?.result?.key;
  };
  const bare = await key({ "hero.pack": "hero" });
  expect(bare).toBeTruthy();
  expect(await key({ "hero.pack": "hero", "hero.pack.import.toml": `id = "${Y}"\n` })).toBe(bare);
  expect(
    await key({ "hero.pack": "hero", "hero.pack.import.toml": `id = "${Y}"\nupper = true\n` }),
  ).not.toBe(bare);
});

test("a saved Scene and the World Hash hold references by id, whichever way the Assets were addressed", async () => {
  const worldOf = async (text: string, note: string) => {
    const o = await open(base);
    await o.client.call("world.spawn_entity", {
      sceneId: "e",
      components: { "game.Holder": { text, note } },
    });
    const { scene } = await o.client.call("scene.save", {});
    return { hash: worldHash(o.app.world).hash, scene };
  };
  const byPath = await worldOf("game.text:models/hero.pack#at", "game.note:a.game.note.toml");
  const byId = await worldOf(`game.text:${Y}#at`, `game.note:${X}`);
  expect(byPath).toEqual(byId);
  expect(JSON.stringify(byPath.scene)).toContain(`game.text:${Y}#at`);
  expect(JSON.stringify(byPath.scene)).not.toContain("hero.pack");
});

test("an Asset held inline refers by id and is the same Asset whichever way it was given", async () => {
  const o = await open(base);
  const held = async (ref: string) => {
    const scene = {
      format: "icicle.scene@1",
      components: { "game.Holder": 1 },
      entities: [{ id: "e", components: { "game.Holder": { note: { uses: [ref] } } } }],
    };
    await o.client.call("scene.load", { scene: scene as never, mode: "replace" });
    const saved = await o.client.call("scene.save", {});
    return JSON.stringify(saved.scene?.entities[0]?.components);
  };
  const byPath = await held("game.text:models/hero.pack#at");
  const byId = await held(`game.text:${Y}#at`);
  expect(byPath).toBe(byId);
  expect(byPath).toContain(`"uses":["game.text:${Y}#at"]`);
});

test("moving a file or directory changes no reference, no other file, no Handle and no World Hash, and reimports it where it is", async () => {
  const o = await open({
    ...base,
    "uses.game.note.toml": `id = "${Z}"\nuses = ["game.text:${Y}#at"]\n`,
  });
  await o.client.call("world.spawn_entity", {
    sceneId: "e",
    components: { "game.Holder": { text: `game.text:${Y}#at`, note: `game.note:${Z}` } },
  });
  await o.settle();
  const ref = `game.text:${Y}#at`;
  const { handle } = await o.client.call("asset.info", { ref });
  const hash = worldHash(o.app.world).hash;
  const before = await o.snapshot();
  expect(
    await o.client.call("asset.move", { from: "models/hero.pack", to: "chars/h.pack" }),
  ).toEqual({
    moved: [
      { from: "models/hero.pack", to: "chars/h.pack" },
      { from: "models/hero.pack.import.toml", to: "chars/h.pack.import.toml" },
    ],
    rewritten: [],
    project: false,
    mentions: [],
  });
  await o.client.call("asset.move", { from: "chars", to: "people/all" });
  expect(worldHash(o.app.world).hash).toBe(hash);
  await o.settle();
  expect(await o.client.call("asset.info", { ref })).toMatchObject({
    ref,
    handle,
    path: "people/all/h.pack#at",
    state: "ready",
  });
  expect(o.app.assets.get(handle)).toBe("people/all/h.pack");
  expect(await o.snapshot()).toEqual({
    "a.game.note.toml": before["a.game.note.toml"],
    "uses.game.note.toml": before["uses.game.note.toml"],
    "people/all/h.pack": before["models/hero.pack"],
    "people/all/h.pack.import.toml": before["models/hero.pack.import.toml"],
  });
  expect((await o.client.call("asset.changes", {})).events.map((e) => e.event)).not.toContain(
    "renamed",
  );
  await o.client.call("asset.move", { from: "people/all/h.pack", to: "models/hero.pack" });
  expect(await o.snapshot()).toEqual(before);
});

test("a file without an id gets one as it moves, and references to it by path become ones by it", async () => {
  const o = await open({
    "hero.pack": "hero",
    "a.game.note.toml": 'uses = ["game.text:hero.pack#at", "game.note:./b.game.note.toml"]\n',
    "b.game.note.toml": 'title = "b"\n',
  });
  const h = o.app.assets.load("game.text:hero.pack#at");
  const moved = await o.client.call("asset.move", { from: "hero.pack", to: "m/hero.pack" });
  const sidecar = await o.read("m/hero.pack.import.toml");
  const id = /^id = "(\w{10})"\n$/.exec(sidecar ?? "")?.[1] as string;
  expect(isAssetId(id)).toBe(true);
  expect(moved).toMatchObject({
    moved: [
      { from: "hero.pack", to: "m/hero.pack" },
      { from: "hero.pack.import.toml", to: "m/hero.pack.import.toml" },
    ],
    rewritten: ["a.game.note.toml"],
  });
  expect(await o.read("a.game.note.toml")).toBe(
    `uses = ["game.text:${id}#at", "game.note:./b.game.note.toml"]\n`,
  );
  expect(o.store.refOf(h)).toBe(`game.text:${id}#at`);
  await o.settle();
  expect(o.app.assets.get(h)).toBe("m/hero.pack");
});

test("a write keeps the file's id whatever it is given, and only a created file gets a new one", async () => {
  const o = await open(base);
  await o.client.call("asset.write", { path: "a.game.note.toml", json: { title: "b" } });
  expect(await o.read("a.game.note.toml")).toBe(`id = "${X}"\ntitle = "b"\n`);
  await o.client.call("asset.write", {
    path: "a.game.note.toml",
    base64: btoa(`id = "${Z}"\ntitle = "c"\n`),
  });
  expect(await o.read("a.game.note.toml")).toBe(`id = "${X}"\ntitle = "c"\n`);
  await o.client.call("asset.configure", { path: "models/hero.pack", patch: { upper: true } });
  expect(await o.read("models/hero.pack.import.toml")).toBe(`id = "${Y}"\nupper = true\n`);
  for (let i = 0; i < 3; i++) {
    await o.client.call("asset.write", { path: "a.game.note.toml", json: { title: "c" } });
  }
  expect(await o.read("a.game.note.toml")).toBe(`id = "${X}"\ntitle = "c"\n`);

  await o.client.call("asset.write", {
    path: "n.game.note.toml",
    json: { title: "n" },
    create: true,
  });
  const created = await o.read("n.game.note.toml");
  expect(created).toMatch(/^id = "[a-z][0-9a-z]{9}"\ntitle = "n"\n$/);
  expect(created).not.toContain(X);
  // Written in no editing session, a file gets no id by itself.
  await o.client.call("asset.write", { path: "p.game.note.toml", json: { title: "p" } });
  expect(await o.read("p.game.note.toml")).toBe('title = "p"\n');
  await o.client.call("asset.write", { path: "new.pack", base64: btoa("new"), create: true });
  expect(await o.read("new.pack.import.toml")).toMatch(/^id = "[a-z][0-9a-z]{9}"\n$/);
});

test("JSON written with references by path is written with ones by id", async () => {
  const o = await open(base);
  await o.client.call("asset.write", {
    path: "u.game.note.toml",
    json: { uses: ["game.text:models/hero.pack#at", "game.text:gone.pack", "models/hero.pack"] },
  });
  expect(await o.read("u.game.note.toml")).toBe(
    `uses = ["game.text:${Y}#at", "game.text:gone.pack", "models/hero.pack"]\n`,
  );
});

test("a copy and an extracted Asset get ids of their own, and the original keeps its", async () => {
  const o = await open(base);
  await o.client.call("asset.copy", { from: "models/hero.pack", to: "models/hero2.pack" });
  await o.client.call("asset.copy", { from: X, to: "a2.game.note.toml" });
  const { files } = await o.client.call("asset.list", {});
  const ids = files.filter((f) => f.id !== undefined).map((f) => f.id);
  expect(new Set(ids).size).toBe(4);
  expect(files.find((f) => f.path === "models/hero.pack")?.id).toBe(Y);
  expect(files.find((f) => f.path === "a.game.note.toml")).toEqual({
    path: "a.game.note.toml",
    id: X,
    kind: "game.note",
  });
  expect(await o.read("a2.game.note.toml")).toMatch(/^id = "\w{10}"\ntitle = "a"\n$/);
});

test("asset.resolve finds an Asset by any way of naming it", async () => {
  const { client, fail } = await open(base);
  const hero = { ref: `game.text:${Y}#at`, id: Y, path: "models/hero.pack#at", kind: "game.text" };
  expect(await client.call("asset.resolve", { ref: "game.text:models/hero.pack#at" })).toEqual(
    hero,
  );
  expect(await client.call("asset.resolve", { ref: `game.text:${Y}#at` })).toEqual(hero);
  expect(await client.call("asset.resolve", { ref: `${Y}#at` })).toEqual({
    id: Y,
    path: "models/hero.pack#at",
  });
  const a = { ref: `game.note:${X}`, id: X, path: "a.game.note.toml", kind: "game.note" };
  expect(await client.call("asset.resolve", { ref: X })).toEqual(a);
  expect(await client.call("asset.resolve", { ref: "a.game.note.toml" })).toEqual(a);
  expect(await client.call("asset.resolve", { ref: `game.note:${Z}` })).toEqual({
    ref: `game.note:${Z}`,
    id: Z,
    kind: "game.note",
  });
  expect(await fail("asset.resolve", { ref: "../x" })).toMatchObject({
    kind: "icicle.invalid_params",
  });
});

test("an id no file has fails to load with the id and where it was last", async () => {
  const o = await open(base);
  const h = o.app.assets.load(`game.note:${X}`);
  await o.settle();
  await o.client.call("asset.delete", { path: "a.game.note.toml" });
  await o.settle();
  expect(o.app.assets.info(h)).toMatchObject({
    state: "failed",
    error: `No file has Asset Id "${X}", last seen at "a.game.note.toml".`,
  });
  const never = o.app.assets.load(`game.note:${Z}`);
  await o.settle();
  expect(o.app.assets.info(never).error).toBe(`No file has Asset Id "${Z}".`);
  const logged = o.app.log.read({}).records.find((r) => r.level === "error");
  expect(logged?.msg).toContain(X);
  expect(logged?.msg).toContain("a.game.note.toml");
});

test("two files with one id are both named, neither loads, and giving one up mends it at once", async () => {
  for (const order of [
    ["a.game.note.toml", "b.game.note.toml"],
    ["b.game.note.toml", "a.game.note.toml"],
  ]) {
    const o = await open(
      Object.fromEntries(order.map((p) => [p, `id = "${X}"\ntitle = "${p}"\n`])),
    );
    const h = o.app.assets.load(`game.note:${X}`);
    await o.settle();
    expect(o.app.assets.info(h)).toMatchObject({
      state: "failed",
      error: `Asset Id "${X}" is in "a.game.note.toml" and "b.game.note.toml".`,
    });
    expect((await o.client.call("asset.broken_refs", {})).broken).toEqual(
      ["a.game.note.toml", "b.game.note.toml"].map((file) => ({
        file,
        ref: X,
        reason: "duplicate_id",
        candidates: ["a.game.note.toml", "b.game.note.toml"],
      })),
    );
    await o.write("b.game.note.toml", `id = "${Y}"\ntitle = "b"\n`);
    await o.client.call("asset.list", {});
    await o.settle();
    expect(o.app.assets.get(h)).toEqual({ title: "a.game.note.toml" });
    expect((await o.client.call("asset.broken_refs", {})).broken).toEqual([]);
  }
});

test("asset.broken_refs tells a reference by path from a broken one, with what to write instead", async () => {
  const project = new Map([
    [
      "icicle.toml",
      'format = "icicle.project@2"\ngame = "icicle.script:gaama1aaaa"\nassets = "assets"\ncode = "src"\n',
    ],
    [
      "src/main.ts",
      `const a = "game.note:${X}", b = "game.text:models/hero.pack#at";\nload("game.note:${Z}"); load(\`game.text:${Y}#gone\`);\nnot("other.kind:${Z}");\n`,
    ],
  ]);
  const { client } = await open(
    {
      ...base,
      "src/game.ts": "",
      "src/game.ts.uid": 'id = "gaama1aaaa"\n',
      "u.game.note.toml": `uses = ["game.text:models/hero.pack#at", "game.text:${Y}#at", "game.note:${Z}", "game.text:gone.pack", "game.text:${Y}#gone", "game.text:${X}", "game.zap:${X}", "game.text:plain.txt"]\n`,
      "plain.txt": "no Asset Kind claims it, so only its path names it",
    },
    { project },
  );
  expect((await client.call("asset.broken_refs", {})).broken).toEqual([
    {
      file: "u.game.note.toml",
      ref: "game.text:models/hero.pack#at",
      reason: "path_ref",
      path: "models/hero.pack",
      fix: `game.text:${Y}#at`,
    },
    { file: "u.game.note.toml", ref: `game.note:${Z}`, reason: "unknown_id" },
    {
      file: "u.game.note.toml",
      ref: "game.text:gone.pack",
      reason: "missing_file",
      path: "gone.pack",
    },
    {
      file: "u.game.note.toml",
      ref: `game.text:${Y}#gone`,
      reason: "missing_asset",
      path: "models/hero.pack",
      candidates: ["#mesh/a", "#at", "#settings"],
    },
    {
      file: "u.game.note.toml",
      ref: `game.text:${X}`,
      reason: "wrong_kind",
      path: "a.game.note.toml",
    },
    { file: "u.game.note.toml", ref: `game.zap:${X}`, reason: "unknown_kind" },
    { file: "src/main.ts", line: 2, ref: `game.note:${Z}`, reason: "unknown_id" },
    {
      file: "src/main.ts",
      line: 2,
      ref: `game.text:${Y}#gone`,
      reason: "missing_asset",
      path: "models/hero.pack",
      candidates: ["#mesh/a", "#at", "#settings"],
    },
  ]);
});

test("asset.delete lists the references to the deleted file's id", async () => {
  const { client } = await open({
    ...base,
    "u.game.note.toml": `uses = ["game.text:${Y}#at", "game.note:${X}"]\n`,
  });
  expect(await client.call("asset.delete", { path: "models", dryRun: true })).toMatchObject({
    deleted: ["models/hero.pack", "models/hero.pack.import.toml"],
    broken: [{ file: "u.game.note.toml", ref: `game.text:${Y}#at` }],
  });
});

test("asset.assign_ids gives every file that takes an id one and makes references by path ones by id, once", async () => {
  const project = new Map([
    [
      "icicle.toml",
      'format = "icicle.project@2"\ngame = "icicle.script:src/main.ts"\nassets = "assets"\ncode = "src"\n\n[settings]\nhero = "game.text:models/hero.pack#at"\n',
    ],
  ]);
  const files = {
    "a.game.note.toml": '# A note\nuses = ["game.text:models/hero.pack#at"] # kept\n',
    "models/hero.pack": "hero",
    "models/kept.pack": "kept",
    "models/kept.pack.import.toml": "upper = true\n",
    "plain.txt": "plain",
  };
  const o = await open(files, { project });
  const h = o.app.assets.load("game.text:models/hero.pack#at");
  const { cursor } = await o.client.call("asset.changes", {});
  const dry = await o.client.call("asset.assign_ids", { dryRun: true });
  expect(await o.snapshot()).toEqual(files);
  const done = await o.client.call("asset.assign_ids", {});
  expect(done.assigned).toEqual(dry.assigned);
  expect(done.assigned.map((a) => a.path)).toEqual([
    "a.game.note.toml",
    "models/hero.pack",
    "models/kept.pack",
  ]);
  expect(done.rewritten).toEqual(["a.game.note.toml", "icicle.toml"]);
  const [a, hero, kept] = done.assigned.map((x) => x.id) as [string, string, string];
  expect(await o.snapshot()).toEqual({
    "a.game.note.toml": `id = "${a}"\n# A note\nuses = ["game.text:${hero}#at"] # kept\n`,
    "models/hero.pack": "hero",
    "models/hero.pack.import.toml": `id = "${hero}"\n`,
    "models/kept.pack": "kept",
    "models/kept.pack.import.toml": `id = "${kept}"\nupper = true\n`,
    "plain.txt": "plain",
  });
  expect(project.get("icicle.toml")).toContain(`hero = "game.text:${hero}#at"`);
  expect((await o.client.call("asset.changes", { since: cursor })).events).toEqual([
    {
      ref: `game.text:${hero}#at`,
      handle: h,
      generation: 1,
      event: "renamed",
      from: "game.text:models/hero.pack#at",
    },
  ]);
  const again = await o.snapshot();
  expect(await o.client.call("asset.assign_ids", {})).toEqual({
    assigned: [],
    problems: [],
    rewritten: [],
  });
  expect(await o.snapshot()).toEqual(again);
});

test("every checkout gives a file without an id the same one", async () => {
  const ids = async (files: Record<string, string>) =>
    Object.fromEntries(
      (await (await open(files)).client.call("asset.assign_ids", {})).assigned.map((a) => [
        a.path.toLowerCase(),
        a.id,
      ]),
    );
  expect(await ids({ "A/Hero.pack": "x\n", "n.game.note.toml": "t = 1\n" })).toEqual(
    await ids({ "a/hero.pack": "x\r\n", "n.game.note.toml": "t = 1\r\n" }),
  );
});

test("files whose text cannot take an id are named with why and left as they are", async () => {
  const files = {
    "conflict.game.note.toml": `<<<<<<< HEAD\nid = "${X}"\n=======\nid = "${Y}"\n>>>>>>> b\n`,
    "side.pack": "x",
    "side.pack.import.toml": `<<<<<<< HEAD\nid = "${X}"\n=======\nid = "${Y}"\n>>>>>>> b\n`,
    "lfs.pack": "version https://git-lfs.github.com/spec/v1\noid sha256:1\nsize 1\n",
    "own.game.note.toml": 'id = "hero"\n',
    "broken.game.note.toml": "a = \n",
    "gone.pack.import.toml": `id = "${Z}"\n`,
    "deep/er/gone.pack.import.toml": "upper = true\n",
  };
  const o = await open(files, { editing: true });
  const { assigned, problems } = await o.client.call("asset.assign_ids", {});
  expect(assigned).toEqual([]);
  expect(Object.fromEntries(problems.map((p) => [p.path, p.problem]))).toEqual({
    "conflict.game.note.toml": "holds merge conflict markers",
    "side.pack.import.toml": "holds merge conflict markers",
    "lfs.pack": "is a Git LFS pointer, whose file is not here",
    "own.game.note.toml": "has an id that is no Asset Id at its start; remove its line",
    "broken.game.note.toml": expect.stringContaining("is not TOML: line 1"),
    "gone.pack.import.toml": expect.stringContaining('has no source file "gone.pack"'),
    "deep/er/gone.pack.import.toml": expect.stringContaining("has no source file"),
  });
  expect(await o.snapshot()).toEqual(files);
  expect(o.warnings().join("\n")).toContain("conflict.game.note.toml");
});

test("only an editing session gives files ids by itself, as it opens and after they were still a while", async () => {
  const files = { "a.game.note.toml": "t = 1\n", "hero.pack": "hero" };
  const run = await open(files, { watch: true });
  await run.client.call("asset.list", {});
  run.tell("a.game.note.toml", "hero.pack");
  await run.settle();
  expect(await run.snapshot()).toEqual(files);

  vi.useFakeTimers();
  const o = await open(files, { editing: true, watch: true });
  expect(await o.read("a.game.note.toml")).toMatch(/^id = "\w{10}"\nt = 1\n$/);
  expect(await o.read("hero.pack.import.toml")).toMatch(/^id = "\w{10}"\n$/);
  await o.write("b.game.note.toml", "t = 2\n");
  o.tell("b.game.note.toml");
  await vi.advanceTimersByTimeAsync(400);
  expect(await o.read("b.game.note.toml")).toBe("t = 2\n");
  o.tell("b.game.note.toml");
  await vi.advanceTimersByTimeAsync(400);
  expect(await o.read("b.game.note.toml")).toBe("t = 2\n");
  await vi.advanceTimersByTimeAsync(200);
  expect(await o.read("b.game.note.toml")).toMatch(/^id = "\w{10}"\nt = 2\n$/);
});

test("in an editing session a file written anew gets an id at once", async () => {
  const o = await open({}, { editing: true });
  await o.client.call("asset.write", { path: "n.game.note.toml", json: { t: 1 } });
  expect(await o.read("n.game.note.toml")).toMatch(/^id = "\w{10}"\nt = 1\n$/);
});

test("a copied file, or a copied directory, gets ids of its own whose references follow the copies", async () => {
  const files = {
    "kit/hero.pack": "hero",
    "kit/hero.pack.import.toml": `id = "${Y}"\n`,
    "kit/a.game.note.toml": `id = "${X}"\nuses = ["game.text:${Y}#at", "game.note:${Z}"]\n`,
    "z.game.note.toml": `id = "${Z}"\n`,
  };
  for (const watch of [true, false]) {
    vi.useFakeTimers();
    const project = new Map<string, string>();
    const o = await open(files, { editing: true, watch, project });
    const h = o.app.assets.load(`game.text:${Y}#at`);
    await o.app.assets.settled();
    const copies = Object.entries(files)
      .filter(([p]) => p.startsWith("kit/"))
      .flatMap(([p, s]) => [
        [p.replace("kit/", "kit2/"), s],
        [p.replace("kit/", "kit3/"), s],
      ]) as [string, string][];
    for (const [p, s] of copies) await o.write(p, s);
    o.tell(...copies.map(([p]) => p));
    await o.client.call("asset.list", {});
    // Until it has an id of its own, a copy is not the original.
    await o.app.assets.settled();
    expect(o.store.ids.pathOf(Y)).toBe("kit/hero.pack");
    await vi.advanceTimersByTimeAsync(1000);
    const after = await o.snapshot();
    for (const [p, s] of Object.entries(files)) expect(after[p]).toBe(s);
    const idOf = (p: string) => /^id = "(\w{10})"/.exec(after[p] as string)?.[1] as string;
    const ids = ["kit", "kit2", "kit3"].flatMap((k) => [
      idOf(`${k}/hero.pack.import.toml`),
      idOf(`${k}/a.game.note.toml`),
    ]);
    expect(new Set(ids).size).toBe(6);
    for (const k of ["kit2", "kit3"]) {
      expect(after[`${k}/a.game.note.toml`]).toContain(
        `uses = ["game.text:${idOf(`${k}/hero.pack.import.toml`)}#at", "game.note:${Z}"]`,
      );
    }
    expect(o.store.refOf(h)).toBe(`game.text:${Y}#at`);
    expect(o.warnings().join("\n")).toContain('"kit2/hero.pack" is a copy of "kit/hero.pack"');
    vi.useRealTimers();
  }
});

test("a file moved outside the engine keeps its id, whatever order the news of it comes in", async () => {
  const orders: string[][][] = [
    [
      ["n/hero.pack", "n/hero.pack.import.toml"],
      ["hero.pack", "hero.pack.import.toml"],
    ],
    [
      ["hero.pack", "hero.pack.import.toml"],
      ["n/hero.pack", "n/hero.pack.import.toml"],
    ],
    [["n/hero.pack.import.toml"], ["hero.pack.import.toml"], ["hero.pack", "n/hero.pack"]],
    [["hero.pack.import.toml", "n/hero.pack.import.toml", "n/hero.pack", "hero.pack"]],
  ];
  for (const order of orders) {
    vi.useFakeTimers();
    const o = await open(
      { "hero.pack": "hero", "hero.pack.import.toml": `id = "${Y}"\n` },
      { editing: true, watch: true },
    );
    const h = o.app.assets.load(`game.text:${Y}#at`);
    await o.settle();
    await o.mv("hero.pack", "n/hero.pack");
    await o.mv("hero.pack.import.toml", "n/hero.pack.import.toml");
    for (const paths of order) {
      o.tell(...paths);
      await o.app.assets.settled();
    }
    await vi.advanceTimersByTimeAsync(1000);
    await o.settle();
    expect(o.store.refOf(h)).toBe(`game.text:${Y}#at`);
    expect(o.app.assets.info(h)).toMatchObject({ state: "ready", path: "n/hero.pack#at" });
    expect(o.app.assets.get(h)).toBe("n/hero.pack");
    expect(await o.snapshot()).toEqual({
      "n/hero.pack": "hero",
      "n/hero.pack.import.toml": `id = "${Y}"\n`,
    });
    vi.useRealTimers();
  }
});

test("Import Settings that arrive after their source file give it their id, also when it had to take one meanwhile", async () => {
  for (const wait of [300, 2000]) {
    vi.useFakeTimers();
    const o = await open(
      { "hero.pack": "hero", "hero.pack.import.toml": `id = "${Y}"\n` },
      { editing: true, watch: true },
    );
    const h = o.app.assets.load(`game.text:${Y}#at`);
    await o.settle();
    await o.mv("hero.pack", "n.pack");
    o.tell("hero.pack", "n.pack");
    const early = o.app.assets.load("game.text:n.pack#at");
    await vi.advanceTimersByTimeAsync(wait);
    expect(await o.read("n.pack.import.toml")).toEqual(
      wait < 500 ? undefined : expect.stringMatching(/^id = /),
    );
    await o.rm("n.pack.import.toml").catch(() => {});
    await o.mv("hero.pack.import.toml", "n.pack.import.toml");
    o.tell("hero.pack.import.toml", "n.pack.import.toml");
    await vi.advanceTimersByTimeAsync(2000);
    await o.settle();
    expect(o.app.assets.info(h)).toMatchObject({
      ref: `game.text:${Y}#at`,
      state: "ready",
      path: "n.pack#at",
    });
    expect(await o.read("n.pack.import.toml")).toBe(`id = "${Y}"\n`);
    // New requests by either address are the one Asset.
    expect(o.app.assets.load("game.text:n.pack#at")).toBe(h);
    if (wait < 500) expect(o.store.refOf(early)).toBe(`game.text:${Y}#at`);
    expect(o.store.ids.holdersOf(Y)).toEqual(["n.pack"]);
    vi.useRealTimers();
  }
});

test("a source file moved without its Import Settings is told of, not given their id", async () => {
  vi.useFakeTimers();
  const o = await open(
    { "hero.pack": "hero", "hero.pack.import.toml": `id = "${Y}"\n` },
    { editing: true, watch: true },
  );
  await o.mv("hero.pack", "n.pack");
  o.tell("hero.pack", "n.pack");
  await vi.advanceTimersByTimeAsync(1000);
  expect(await o.read("n.pack.import.toml")).not.toContain(Y);
  expect(o.warnings().join("\n")).toContain(
    '"hero.pack.import.toml" has no source file "hero.pack"; move it beside the file it belongs to or delete it.',
  );
});

test("references follow files that swap names outside the engine", async () => {
  for (const watch of [true, false]) {
    const o = await open(
      {
        "a.game.note.toml": `id = "${X}"\nt = "was a"\n`,
        "b.game.note.toml": `id = "${Y}"\nt = "was b"\n`,
      },
      { watch },
    );
    const a = o.app.assets.load(`game.note:${X}`);
    const b = o.app.assets.load(`game.note:${Y}`);
    await o.settle();
    await o.mv("a.game.note.toml", "t.toml");
    await o.mv("b.game.note.toml", "a.game.note.toml");
    await o.mv("t.toml", "b.game.note.toml");
    if (watch) o.tell("a.game.note.toml", "b.game.note.toml");
    else await o.client.call("asset.list", {});
    await o.settle();
    expect(o.app.assets.get(a)).toEqual({ t: "was a" });
    expect(o.app.assets.get(b)).toEqual({ t: "was b" });
    expect(o.app.assets.info(a).path).toBe("b.game.note.toml");
  }
});

test("where no Asset Source tells of changes, an Asset of a file moved meanwhile loads from where it is", async () => {
  const o = await open(base);
  const h = o.app.assets.load(`game.note:${X}`);
  await o.mv("a.game.note.toml", "moved/a.game.note.toml");
  o.app.assets.reload(`game.note:${X}`);
  await o.settle();
  expect(o.app.assets.info(h)).toMatchObject({ state: "ready", path: "moved/a.game.note.toml" });
});

test("an editing session opened again knows copies and lost ids by its cache, and is the same without or with a bad one", async () => {
  const files = { "a.game.note.toml": `id = "${X}"\nt = 1\n` };
  const project = new Map<string, string>();
  const first = await open(files, { editing: true, project });
  const cache = ".icicle/cache/asset-ids.json";
  expect(JSON.parse(project.get(cache) as string)).toEqual({ [X]: "a.game.note.toml" });
  // While it is closed: a copy, and the original's line lost.
  await first.write("b.game.note.toml", files["a.game.note.toml"]);
  const copied = await open({}, { editing: true, project, memory: first.held });
  expect(await copied.read("a.game.note.toml")).toBe(files["a.game.note.toml"]);
  expect(await copied.read("b.game.note.toml")).toMatch(/^id = "(?!x111111111)\w{10}"\nt = 1\n$/);

  await first.write("a.game.note.toml", "t = 1\n");
  const lost = await open({}, { editing: true, project, memory: first.held });
  expect(await lost.read("a.game.note.toml")).toBe(files["a.game.note.toml"]);
  expect(lost.warnings().join("\n")).toContain('"a.game.note.toml" lost its Asset Id');

  for (const bad of ["", '{"x1', '{"x111111111": "elsewhere.game.note.toml"}']) {
    const o = await open(files, { editing: true, project: new Map([[cache, bad]]) });
    expect(await o.snapshot()).toEqual(files);
    expect(o.store.ids.pathOf(X)).toBe("a.game.note.toml");
  }
  // Without one, no file is known to have had an id two have.
  const dup = { ...files, "b.game.note.toml": files["a.game.note.toml"] };
  const cold = await open(dup, { editing: true });
  expect(await cold.snapshot()).toEqual(dup);
  expect(cold.warnings().join("\n")).toContain("b.game.note.toml");
});

test("asset.assign_ids with fix leaves an id two files came with to the shorter path", async () => {
  const files = {
    "a/deep.game.note.toml": `id = "${X}"\nt = 1\n`,
    "b.game.note.toml": `id = "${X}"\nt = 2\n`,
  };
  const o = await open(files);
  expect((await o.client.call("asset.assign_ids", {})).problems).toEqual([
    {
      path: "a/deep.game.note.toml",
      problem: `has the Asset Id "${X}" that "b.game.note.toml" has too`,
    },
  ]);
  expect(await o.snapshot()).toEqual(files);
  const { assigned } = await o.client.call("asset.assign_ids", { fix: true });
  expect(assigned).toMatchObject([{ path: "a/deep.game.note.toml", copyOf: "b.game.note.toml" }]);
  expect(await o.read("b.game.note.toml")).toBe(files["b.game.note.toml"]);
  expect((await o.client.call("asset.broken_refs", {})).broken).toEqual([]);
});

test("ids of files that cannot be written clash loudly too, and package files get none", async () => {
  const lib = (name: string): AssetSource => ({
    ...memoryAssetSource(`game.${name}`, { "a.game.note.toml": `id = "${X}"\n` }, `@${name}/`),
  });
  const { write: _, remove: __, move: ___, ...one } = lib("one");
  const { write: ____, remove: _____, move: ______, ...two } = lib("two");
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        build: (b) =>
          void b
            .add(AssetKindKind, note)
            .add(AssetSourceKind, one)
            .add(AssetSourceKind, two)
            .add(
              AssetSourceKind,
              memoryAssetSource("game.three", { "c.game.note.toml": "t = 1\n" }, "@three/"),
            ),
      }),
    ],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: true,
      coreBudget: 1,
      assignIds: true,
    },
  });
  apps.push(app);
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  expect((await client.call("asset.broken_refs", {})).broken).toEqual(
    ["@one/a.game.note.toml", "@two/a.game.note.toml"].map((file) => ({
      file,
      ref: X,
      reason: "duplicate_id",
      candidates: ["@one/a.game.note.toml", "@two/a.game.note.toml"],
    })),
  );
  const store = storeOf(app);
  expect(store.canonical("game.note:@three/c.game.note.toml")).toBe(
    "game.note:@three/c.game.note.toml",
  );
});

test("a saved Scene file keeps its id, and one saved anew in an editing session gets one", async () => {
  const project = new Map([["s.scene.toml", `id = "${Z}"\nformat = "icicle.scene@1"\n`]]);
  const o = await open(base, { editing: true, project });
  await o.client.call("scene.save", { path: "s.scene.toml" });
  expect(project.get("s.scene.toml")).toMatch(new RegExp(`^id = "${Z}"\nformat = `));
  await o.client.call("scene.load", { path: "s.scene.toml", mode: "replace" });
  await o.client.call("scene.save", { path: "new.scene.toml" });
  expect(project.get("new.scene.toml")).toMatch(/^id = "\w{10}"\nformat = /);
  const run = await open(base, { project });
  await run.client.call("scene.save", { path: "out.scene.toml" });
  expect(project.get("out.scene.toml")).toMatch(/^format = /);
});

test("undoing a move by moving back, and a deletion by writing the file back, gives the ids as they were", async () => {
  const o = await open(base, { editing: true });
  const before = await o.snapshot();
  await o.client.call("asset.delete", { path: "a.game.note.toml" });
  await o.client.call("asset.write", { path: "a.game.note.toml", json: { title: "a" } });
  expect(await o.snapshot()).toEqual(before);
});

test("an Asset whose file lost its id line is ready again once the editing session gives the id back", async () => {
  for (const watch of [true, false]) {
    vi.useFakeTimers();
    const o = await open(base, { editing: true, watch });
    const h = o.app.assets.load(`game.note:${X}`);
    await o.settle();
    await o.write("a.game.note.toml", 'title = "a2"\n');
    if (watch) o.tell("a.game.note.toml");
    else await o.client.call("asset.list", {});
    await vi.advanceTimersByTimeAsync(1000);
    await o.settle();
    expect(await o.read("a.game.note.toml")).toBe(`id = "${X}"\ntitle = "a2"\n`);
    expect(o.app.assets.info(h).state).toBe("ready");
    expect(o.app.assets.get(h)).toEqual({ title: "a2" });
    vi.useRealTimers();
  }
});

test("a write keeps the id another App or a person gave the file meanwhile", async () => {
  const memory = memoryAssetSource("game.files", { "n.game.note.toml": "t = 1\n", "n.pack": "n" });
  for (const editing of [false, true]) {
    const other = await open({}, { memory, editing: true });
    const o = await open({}, { memory, editing });
    for (const id of [X, Y]) {
      await other.write("n.game.note.toml", `id = "${id}"\nt = 1\n`);
      await other.write("n.pack.import.toml", `id = "${id === X ? Y : Z}"\n`);
      await o.client.call("asset.write", { path: "n.game.note.toml", json: { t: 2 } });
      await o.client.call("asset.configure", { path: "n.pack", patch: { upper: true } });
      expect(await o.read("n.game.note.toml")).toBe(`id = "${id}"\nt = 2\n`);
      expect(await o.read("n.pack.import.toml")).toContain(id === X ? Y : Z);
    }
    // Made by one App, written by the other.
    const made = `made-${editing}`;
    await other.client.call("asset.write", {
      path: `${made}.game.note.toml`,
      json: { t: 1 },
      create: true,
    });
    await other.client.call("asset.write", {
      path: `${made}.pack`,
      base64: btoa("a"),
      create: true,
    });
    const [note, pack] = [
      await o.read(`${made}.game.note.toml`),
      await o.read(`${made}.pack.import.toml`),
    ];
    await o.client.call("asset.write", { path: `${made}.game.note.toml`, json: { t: 1 } });
    await o.client.call("asset.write", { path: `${made}.pack`, base64: btoa("b") });
    expect(await o.read(`${made}.game.note.toml`)).toBe(note);
    expect(await o.read(`${made}.pack.import.toml`)).toBe(pack);
  }
});

test("a file written where one was before it moved outside the engine gets an id of its own", async () => {
  const o = await open(base, { editing: true });
  await o.mv("a.game.note.toml", "b.game.note.toml");
  await o.client.call("asset.write", { path: "a.game.note.toml", json: { t: 2 } });
  expect(await o.read("a.game.note.toml")).toMatch(/^id = "(?!x111111111)\w{10}"\nt = 2\n$/);
  expect(o.store.ids.pathOf(X)).toBe("b.game.note.toml");
});

test("a write of an id that is no Asset Id at its file's start fails and leaves the file as it was", async () => {
  const o = await open(base, { editing: true });
  for (const params of [
    { path: "q.game.note.toml", base64: btoa('id = "foo"\nt = 1\n'), create: true },
    { path: "q.game.note.toml", json: { t: 1, id: Z } },
    { path: "a.game.note.toml", json: { id: "foo" } },
  ]) {
    expect(await o.fail("asset.write", params)).toMatchObject({
      message: expect.stringContaining("no Asset Id at its start"),
    });
  }
  expect(
    await o.fail("asset.configure", { path: "models/hero.pack", patch: { id: "foo" } }),
  ).toBeInstanceOf(Error);
  expect(await o.snapshot()).toEqual(base);
});

test("Import Settings with merge conflict markers get no id, whatever is written or copied", async () => {
  const conflict = `<<<<<<< ours\nid = "${Y}"\n=======\nid = "${Z}"\n>>>>>>> theirs\n`;
  const o = await open({ "h.pack": "x", "h.pack.import.toml": conflict }, { editing: true });
  await o.client.call("asset.write", { path: "h.pack", base64: btoa("y") });
  await o.client.call("asset.copy", { from: "h.pack", to: "k.pack" });
  expect(await o.fail("asset.move", { from: "h.pack", to: "m.pack" })).toBeInstanceOf(Error);
  expect(await o.snapshot()).toEqual({
    "h.pack": "y",
    "h.pack.import.toml": conflict,
    "k.pack": "y",
    "k.pack.import.toml": conflict,
  });
});

test("many Assets whose id no file has look at the files once", async () => {
  const held = memoryAssetSource("game.files", base);
  let looks = 0;
  const ids = () => {
    looks++;
    return held.ids?.() ?? [];
  };
  const o = await open({}, { memory: { ...held, ids } });
  for (let i = 0; i < 100; i++) o.app.assets.load(`game.note:q${String(i).padStart(9, "0")}`);
  await o.settle();
  // As the first is bound, and as they load.
  expect(looks).toBe(2);
});

test("files in dot directories and node_modules get no id", async () => {
  const files = {
    ".trash/a.game.note.toml": `id = "${X}"\n`,
    "node_modules/p/b.game.note.toml": "t = 1\n",
  };
  const o = await open(files, { editing: true });
  await o.client.call("asset.assign_ids", {});
  expect(await o.snapshot()).toEqual(files);
});

test("asset.assign_ids knows copies and lost ids by the cache, outside an editing session too", async () => {
  const project = new Map([
    [
      ".icicle/cache/asset-ids.json",
      JSON.stringify({ [X]: "long/a.game.note.toml", [Y]: "l.pack" }),
    ],
  ]);
  const o = await open(
    {
      "b.game.note.toml": `id = "${X}"\n`,
      "long/a.game.note.toml": `id = "${X}"\n`,
      "l.pack": "l",
    },
    { project },
  );
  await o.client.call("asset.assign_ids", { fix: true });
  expect(o.store.ids.pathOf(X)).toBe("long/a.game.note.toml");
  expect(await o.read("l.pack.import.toml")).toBe(`id = "${Y}"\n`);
});

test("Import Settings named in another letter case keep their id and settings where that is one file", async () => {
  const held = memoryAssetSource("game.files", {
    "Hero.pack": "x",
    "hero.pack.import.toml": `id = "${Y}"\nupper = true\n`,
  });
  const at = (path: string) =>
    path.toLowerCase() === "hero.pack.import.toml" ? "hero.pack.import.toml" : path;
  const o = await open(
    {},
    {
      editing: true,
      memory: {
        ...held,
        read: (path) => held.read(at(path)),
        write: (path, bytes) => held.write?.(at(path), bytes) as Promise<void>,
      },
    },
  );
  expect(await o.read("hero.pack.import.toml")).toBe(`id = "${Y}"\nupper = true\n`);
  expect(o.warnings().join("\n")).toContain(
    '"Hero.pack.import.toml" is there in another letter case; name it as its source file.',
  );
});
