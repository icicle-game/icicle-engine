import { expect, test, vi } from "vitest";
import { createApp } from "./app.ts";
import {
  AssetEvent,
  type AssetKind,
  AssetKindKind,
  type AssetSource,
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  asset,
  bakedAssetSource,
  longestClaim,
  memoryAssetSource,
  NotFoundError,
  parseAsset,
  splitEnding,
} from "./asset.ts";
import { assetPath } from "./asset-ref.ts";
import { array, ComponentKind, defineComponent, type JsonObject, jsonSchema } from "./component.ts";
import { type Importer, ImporterKind } from "./importer.ts";
import { definePlugin } from "./plugin.ts";
import { AppBuildError } from "./registry.ts";
import { defineResource, ResourceKind } from "./resource.ts";
import { loadScene, saveScene, worldHash } from "./scene.ts";
import { First } from "./schedule.ts";
import { schema } from "./schema.ts";
import { defineSystem, readMessages } from "./system.ts";
import { parseToml, tomlText } from "./toml.ts";
import { SceneError } from "./value-codec.ts";

const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => new TextDecoder().decode(bytes),
};

async function appWith(source: AssetSource, ...kinds: AssetKind[]) {
  const events: string[] = [];
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(AssetSourceKind, source);
      for (const k of [text, ...kinds]) app.add(AssetKindKind, k);
      app.addSystems(First, [
        defineSystem({
          id: "game.events",
          params: { seen: readMessages(AssetEvent) },
          run: ({ seen }) => {
            for (const e of seen) events.push(`${e.event} ${e.asset}`);
          },
        }),
      ]);
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  return { app, assets: app.assets, events };
}

test("a load takes effect at the start of the next Step, not when its read completes", async () => {
  const { app, assets, events } = await appWith(
    memoryAssetSource("game.files", { "a.txt": "hello" }),
  );
  const a = assets.load("game.text:a.txt");
  expect(a).toBe(1);
  expect(assets.info(a)).toEqual({
    ref: "game.text:a.txt",
    path: "a.txt",
    state: "loading",
    generation: 1,
    pending: true,
  });

  await assets.settled();
  expect(assets.info(a).state).toBe("loading");
  expect(assets.get(a)).toBeUndefined();

  app.step(0);
  expect(assets.info(a).state).toBe("ready");
  expect(assets.get(a)).toBe("hello");
  expect(events).toEqual(["loaded 1"]);
});

test("Asset Paths are canonical, so spellings of one path share a Handle", async () => {
  const { assets } = await appWith(memoryAssetSource("game.files", {}));
  const a = assets.load("game.text:dir/a.txt#part/0");
  expect(assets.load("game.text:./dir//a.txt#part/0")).toBe(a);
  expect(assets.info(a).ref).toBe("game.text:dir/a.txt#part/0");
  expect(assets.load("game.text:dir/A.txt#part/0")).not.toBe(a);
});

test("an Asset Store lookup resolves a requested reference without requesting or retaining it", async () => {
  const { app, assets, events } = await appWith(
    memoryAssetSource("game.files", { "dir/a.txt": "hello" }),
  );
  const store = app.world.resource(AssetsResource) as AssetStore;
  const ref = "game.text:dir/a.txt";
  const alias = "game.text:./dir//a.txt";
  expect(store.lookup(alias)).toBeUndefined();
  const handle = assets.load(ref);
  expect(handle).toBe(1);
  expect(store.lookup(alias)).toBe(handle);
  await assets.settled();
  app.step(0);
  assets.release(ref);
  expect(store.lookup(alias)).toBe(handle);
  app.step(0);
  expect(assets.info(handle).state).toBe("released");
  expect(store.lookup(alias)).toBe(handle);
  expect(events).toEqual(["loaded 1", "released 1"]);
});

test.each([
  ["game.text:../a.txt", 'Asset Path "../a.txt" cannot contain ".."'],
  ["game.text:dir\\a.txt", 'Asset Path "dir\\a.txt" must use forward slashes'],
  ["game.text:c:/a.txt", 'Asset Path "c:/a.txt" cannot contain ":"'],
  ["game.text:/a.txt", 'Asset Path "/a.txt" must be relative'],
  ["game.text:a.txt#", 'Asset Path "a.txt#" needs one name after "#"'],
  ["game.text:", 'Asset Path "" names no file'],
  ["a.txt", '"a.txt" is not "<Asset Kind>:<Asset Id or Asset Path>"'],
  ["game.mesh:a.txt", '"game.mesh:a.txt" names no registered Asset Kind "game.mesh"'],
])("load(%j) throws", async (ref, message) => {
  const { assets } = await appWith(memoryAssetSource("game.files", {}));
  expect(() => assets.load(ref)).toThrow(message);
});

test.each(['a"b.png', "a\nb.png", "a.png#x\u0000"])(
  "Asset Path %j cannot hold a quote or a control character",
  (path) => {
    expect(() => assetPath(path)).toThrow(RangeError);
    expect(() => assetPath(path)).toThrow("cannot contain");
  },
);

test("an Asset Path is read from the source with the longest matching prefix, without the prefix and name", async () => {
  const game = definePlugin({
    name: "game",
    build(b) {
      b.add(
        AssetSourceKind,
        memoryAssetSource("game.files", { "@game/a.txt": "root", "b.txt": "root" }),
      );
      b.add(AssetSourceKind, memoryAssetSource("game.builtIn", { "a.txt": "built in" }, "@game/"));
      b.add(AssetKindKind, text);
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const a = app.assets.load("game.text:@game/a.txt#x");
  const b = app.assets.load("game.text:b.txt");
  await app.assets.settled();
  app.step(0);
  expect([app.assets.get(a), app.assets.get(b)]).toEqual(["built in", "root"]);
});

test("an Asset Source prefix must end with a slash", () => {
  const game = definePlugin({
    name: "game",
    build(b) {
      b.add(AssetSourceKind, memoryAssetSource("game.files", {}, "@game"));
    },
  });
  expect(() => createApp({ plugins: [game] })).toThrow('its prefix "@game" must end with "/"');
});

const Label = defineComponent("game.Label", {
  text: asset("game.text"),
  more: array(asset("game.text"), 2),
});

async function labelApp(source: AssetSource, mode: "edit" | "play" = "play") {
  const events: string[] = [];
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(AssetSourceKind, source).add(AssetKindKind, text).add(ComponentKind, Label);
      app.addSystems(First, [
        defineSystem({
          id: "game.events",
          params: { seen: readMessages(AssetEvent) },
          run: ({ seen }) => {
            for (const e of seen) events.push(`${e.event} ${e.asset}`);
          },
        }),
      ]);
    },
  });
  const app = createApp({ plugins: [game], mode });
  await app.start();
  return { app, events };
}

test("Scenes hold reference strings, which load back as Handles", async () => {
  const { app } = await labelApp(memoryAssetSource("game.files", {}));
  const a = app.assets.load("game.text:a.txt");
  app.world.spawn([Label, { text: a, more: [0, a] }]);
  const { scene } = saveScene(app.world);
  expect(scene.entities).toEqual([
    {
      id: "~0",
      components: { "game.Label": { text: "game.text:a.txt", more: [null, "game.text:a.txt"] } },
    },
  ]);

  const { app: other } = await labelApp(memoryAssetSource("game.files", {}));
  other.assets.load("game.text:b.txt");
  const [e] = loadScene(other.world, JSON.parse(JSON.stringify(scene)));
  expect(other.world.get(e as number, Label)).toEqual({ text: 2, more: [0, 2] });
  expect(other.assets.info(2).ref).toBe("game.text:a.txt");
  expect(worldHash(other.world).hash).toBe(worldHash(app.world).hash);
});

test("a Resource's asset field round-trips through a Scene", async () => {
  const Theme = defineResource("game.Theme", { font: asset("game.text") });
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(AssetKindKind, text).add(ResourceKind, Theme);
    },
  });
  const [a, b] = [createApp({ plugins: [game] }), createApp({ plugins: [game] })];
  b.assets.load("game.text:other.txt");
  a.world.insertResource(Theme, { font: a.assets.load("game.text:font.txt") });
  loadScene(b.world, saveScene(a.world).scene);
  expect(b.assets.info(b.world.resource(Theme).font).ref).toBe("game.text:font.txt");
  expect(worldHash(b.world).hash).toBe(worldHash(a.world).hash);
});

test("the World Hash counts an Asset by its reference, not its Handle", async () => {
  const { app: a } = await labelApp(memoryAssetSource("game.files", {}));
  const { app: b } = await labelApp(memoryAssetSource("game.files", {}));
  const [x, y] = ["x", "y"].map((n) => a.assets.load(`game.text:${n}.txt`)) as [number, number];
  const [y2, x2] = ["y", "x"].map((n) => b.assets.load(`game.text:${n}.txt`)) as [number, number];
  a.world.spawn([Label, { text: x, more: [y, 0] }]);
  b.world.spawn([Label, { text: x2, more: [y2, 0] }]);
  expect(x).not.toBe(x2);
  expect(worldHash(b.world).hash).toBe(worldHash(a.world).hash);

  b.world.spawn([Label, { text: y2, more: [x2, 0] }]);
  a.world.spawn([Label, { text: y, more: [0, x] }]);
  expect(worldHash(b.world).hash).not.toBe(worldHash(a.world).hash);
});

test("a reference of another Asset Kind fails the Scene at its field", async () => {
  const { app } = await labelApp(memoryAssetSource("game.files", {}));
  const scene = (more: unknown) => ({
    format: "icicle.scene@1" as const,
    components: { "game.Label": 1 },
    entities: [{ id: "a", components: { "game.Label": { more } } }],
  });
  expect(() => loadScene(app.world, scene([null, "game.mesh:a.glb"]) as never)).toThrow(
    new SceneError(
      "entities[0].components.game.Label.more[1]",
      'must be a "game.text" reference, not "game.mesh:a.glb"',
    ),
  );
  expect(() => loadScene(app.world, scene([null, "game.text:../a.txt"]) as never)).toThrow(
    'entities[0].components.game.Label.more[1] Asset Path "../a.txt" cannot contain ".."',
  );
});

test("the JSON Schema of an asset field is a reference string of its kind, the kind under x-icicle", () => {
  const ref = {
    type: ["string", "null"],
    pattern: "^(game\\.text:|$)",
    "x-icicle": { asset: "game.text" },
  };
  expect(jsonSchema(Label).properties).toEqual({
    text: { ...ref, default: null },
    more: {
      type: "array",
      items: ref,
      minItems: 2,
      maxItems: 2,
      default: [null, null],
    },
  });
});

/** Runs a scenario whose reads finish after random delays; returns its events and World Hash. */
async function shuffledRun(seed: number) {
  let s = seed;
  const delay = () => {
    s = (s * 1103515245 + 12345) % 2 ** 31;
    return s % 20;
  };
  const names = ["a", "b", "c", "d", "e", "f"];
  const files = Object.fromEntries(names.map((n) => [`${n}.txt`, n]));
  const delays = Object.fromEntries(names.map((n) => [`${n}.txt`, delay()]));
  const { app, events } = await labelApp(slow(files, delays));
  for (const n of names) {
    const h = app.assets.load(`game.text:${n}.txt`);
    app.world.spawn([Label, { text: h }]);
    await app.assets.settled();
    app.step(1 / 60);
  }
  return { events, hash: worldHash(app.world).hash, delays };
}

test("with reads finishing out of order, events and the World Hash are the same every run", async () => {
  const one = await shuffledRun(1);
  const two = await shuffledRun(7);
  expect(two.delays).not.toEqual(one.delays);
  expect(two.events).toEqual(one.events);
  expect(two.hash).toBe(one.hash);
});

test("loads take effect in Edit Mode without changing the World Hash", async () => {
  const { app } = await labelApp(memoryAssetSource("game.files", { "a.txt": "a" }), "edit");
  app.world.spawn([Label, { text: app.assets.load("game.text:a.txt") }]);
  const before = worldHash(app.world).hash;
  await app.assets.settled();
  app.step(1 / 60);
  expect(app.assets.get(1)).toBe("a");
  expect(worldHash(app.world).hash).toBe(before);
});

/** A source whose reads finish after the given delays, in milliseconds, by path. */
function slow(files: Record<string, string>, delays: Record<string, number>): AssetSource {
  const inner = memoryAssetSource("game.files", files);
  return {
    ...inner,
    read: async (path) => {
      await new Promise((resolve) => setTimeout(resolve, delays[path] ?? 0));
      return inner.read(path);
    },
  };
}

test("finished loads take effect in request order, whatever order their reads finish in", async () => {
  const files = { "a.txt": "a", "b.txt": "b", "c.txt": "c" };
  const { app, assets, events } = await appWith(
    slow(files, { "a.txt": 30, "b.txt": 0, "c.txt": 15 }),
  );
  const handles = ["a", "b", "c"].map((n) => assets.load(`game.text:${n}.txt`));
  expect(handles).toEqual([1, 2, 3]);
  await assets.settled();
  app.step(0);
  expect(events).toEqual(["loaded 1", "loaded 2", "loaded 3"]);
});

test("a memory Asset Source rejects a read of a file it does not hold with a NotFoundError", async () => {
  const source = memoryAssetSource("game.files", { "a.txt": "a" });
  const read = source.read("b.txt").catch((e: unknown) => e);
  expect(await read).toBeInstanceOf(NotFoundError);
  expect(await read).toMatchObject({ name: "NotFoundError", message: 'No file "b.txt".' });
});

test("a failed load reports why, at the start of a Step", async () => {
  const { app, assets, events } = await appWith(memoryAssetSource("game.files", {}));
  const missing = assets.load("game.text:missing.txt");
  await assets.settled();
  app.step(0);
  expect(assets.info(missing)).toEqual({
    ref: "game.text:missing.txt",
    path: "missing.txt",
    state: "failed",
    generation: 1,
    pending: false,
    error: 'No file "missing.txt".',
  });
  expect(events).toEqual(["failed 1"]);
});

test("a file whose extension another Asset Kind claims fails to load, naming both kinds", async () => {
  const scene: AssetKind<string> = { ...text, id: "game.scene", extensions: [".game.scene.toml"] };
  const files = memoryAssetSource("game.files", {
    "a.game.scene.toml": "s",
    "dir/b.game.scene.toml": "t",
  });
  const { app, assets } = await appWith(files, scene);
  const wrong = assets.load("game.text:a.game.scene.toml");
  const right = assets.load("game.scene:dir/b.game.scene.toml");
  await assets.settled();
  app.step(0);
  expect(assets.info(wrong)).toMatchObject({
    state: "failed",
    error: '"a.game.scene.toml" is an Asset of kind "game.scene", not "game.text".',
  });
  expect(assets.get(right)).toBe("t");
});

test("a baked Asset Source serves each Asset by its Asset Manifest, and no Importer runs", async () => {
  let imports = 0;
  const pair: Importer = {
    id: "game.pair",
    version: 1,
    extensions: [".pair"],
    produces: ["game.text"],
    settings: schema.raw({}),
    defaults: {},
    async import() {
      imports++;
      return {};
    },
  };
  const manifest = {
    format: "icicle.assetManifest@1",
    assets: {
      "data/a.pair#left": "1.bin",
      "data/a.pair#right": "2.bin",
      "data/notes.txt": "3.bin",
      "other/notes.txt": "1.bin",
    },
    ids: { "data/a.pair": "k7m2qx9rtv" },
  } as const;
  const baked = memoryAssetSource("game.baked", {
    "1.bin": "L",
    "2.bin": "R",
    "3.bin": "N",
  });
  const source = bakedAssetSource("game.release", "data/", baked.read, () => manifest);
  const game = definePlugin({
    name: "game",
    build: (app) =>
      void app.add(AssetSourceKind, source).add(AssetKindKind, text).add(ImporterKind, pair),
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const refs = ["a.pair#left", "a.pair#right", "notes.txt", "a.pair#gone"].map((p) => `data/${p}`);
  const handles = refs.map((p) => app.assets.load(`game.text:${p}`));
  expect(app.assets.load("game.text:k7m2qx9rtv#left")).toBe(handles[0]);
  await app.assets.settled();
  app.step(0);
  expect(handles.slice(0, 3).map((h) => app.assets.get(h))).toEqual(["L", "R", "N"]);
  expect(app.assets.info(handles[3] as number)).toMatchObject({
    state: "failed",
    error: 'No Baked Data for "data/a.pair#gone".',
  });
  expect(imports).toBe(0);
  expect(await source.list?.()).toEqual(["notes.txt"]);
});

test.each([
  ["game.note", ".note", ".game.<word>.toml"],
  ["game.note", ".note.toml", ".game.<word>.toml"],
  ["game.note", ".acme.note.toml", ".game.<word>.toml"],
  ["game.note", ".game.Note.toml", ".game.<word>.toml"],
  ["game.note", ".game.side.note.toml", ".game.<word>.toml"],
  ["game.note", ".game.import.toml", ".game.<word>.toml"],
  ["icicle.note", ".icicle.note.toml", ".<word>.toml"],
  ["icicle.note", ".toml", ".<word>.toml"],
  ["icicle.note", ".import.toml", ".<word>.toml"],
])("an Asset Kind %s cannot claim %s", (id, ending, form) => {
  const add = definePlugin({
    name: id.split(".")[0] as string,
    build: (app) => app.add(AssetKindKind, { ...text, id, extensions: [ending] }),
  });
  let error: unknown;
  try {
    createApp({ plugins: [add] });
  } catch (e) {
    error = e;
  }
  expect(error).toBeInstanceOf(AppBuildError);
  expect(error).toMatchObject({
    issues: [{ code: "asset/ending-form", kind: "icicle.assetKind", id }],
  });
  expect(String(error)).toContain(
    `Asset Kind "${id}" (Plugin "${add.name}") claims "${ending}", but its authored files must end in "${form}"`,
  );
});

test.each([
  ["game.note", ".game.note.toml"],
  ["game.note", ".game.side-note.toml"],
  ["icicle.note", ".note.toml"],
])("an Asset Kind %s can claim %s", (id, ending) => {
  const add = definePlugin({
    name: id.split(".")[0] as string,
    build: (app) => app.add(AssetKindKind, { ...text, id, extensions: [ending] }),
  });
  expect(() => createApp({ plugins: [add] })).not.toThrow();
});

test("a file is claimed by its longest ending after a name; a bare ending and Import Settings are nobody's", () => {
  const material = { id: "material", extensions: [".material.toml"] };
  const any = { id: "any", extensions: [".toml"] };
  const claim = (file: string) => longestClaim([any, material], file)?.id;
  expect(claim("a/hero.v2.material.toml")).toBe("material");
  expect(claim("a/HERO.MATERIAL.TOML")).toBe("material");
  expect(claim("a/plain.toml")).toBe("any");
  expect(longestClaim([material], "a/plain.toml")).toBeUndefined();
  expect(longestClaim([material], "a/.material.toml")).toBeUndefined();
  expect(longestClaim([material], ".material.toml")).toBeUndefined();
  expect(longestClaim([material], "material.toml")).toBeUndefined();
  expect(claim("a/hero.glb.import.toml")).toBeUndefined();
});

test("splitEnding parts a path at its claimed ending, Import Settings at their source's, any other at its last dot", () => {
  const claimants = [
    { extensions: [".material.toml"] },
    { extensions: [".acme.note.toml"] },
    { extensions: [".glb"] },
  ];
  const split = (path: string) => splitEnding(claimants, path);
  expect(split("a.b/hero.v2.material.toml")).toEqual(["a.b/hero.v2", ".material.toml"]);
  expect(split("intro.acme.note.toml")).toEqual(["intro", ".acme.note.toml"]);
  expect(split("a/HERO.GLB")).toEqual(["a/HERO", ".GLB"]);
  expect(split("a/hero.glb.import.toml")).toEqual(["a/hero", ".glb.import.toml"]);
  expect(split("a/data.csv")).toEqual(["a/data", ".csv"]);
  expect(split("a/data.v2.toml")).toEqual(["a/data.v2", ".toml"]);
  expect(split("a.b/LICENSE")).toEqual(["a.b/LICENSE", ""]);
  expect(split("a/.hidden")).toEqual(["a/.hidden", ""]);
});

test("parseAsset reads a kind's authored file as TOML only and what an Importer makes as JSON", () => {
  const parse = (path: string, source: string) =>
    parseAsset(".material.toml", path, new TextEncoder().encode(source));
  expect(parse("a/hero.material.toml", "rough = 1")).toEqual({ rough: 1 });
  expect(() => parse("a/hero.material.toml", '{ "rough": 1 }')).toThrow(/line 1/);
  expect(parse("hero.glb#material/Body", '{ "rough": 1 }')).toEqual({ rough: 1 });
  expect(parse("hero.glb#x.material.toml", '{ "rough": 1 }')).toEqual({ rough: 1 });
  expect(parse("hero.glb", '{ "rough": 1 }')).toEqual({ rough: 1 });
  expect(parse("#inline/1", '{ "rough": 1 }')).toEqual({ rough: 1 });
});

test("what a decode warns about shows in the Asset's info, once per load", async () => {
  const shouty: AssetKind<string> = {
    id: "game.shouty",
    decode: (bytes, ctx) => {
      ctx.warn("shouting is not supported; read as is.");
      return new TextDecoder().decode(bytes);
    },
  };
  const { app, assets } = await appWith(memoryAssetSource("game.files", { "a.txt": "HI" }), shouty);
  const a = assets.load("game.shouty:a.txt");
  const plain = assets.load("game.text:a.txt");
  await assets.settled();
  app.step(0);
  assets.reload("game.shouty:a.txt");
  await assets.settled();
  app.step(0);

  expect(assets.info(a).warnings).toEqual(["shouting is not supported; read as is."]);
  expect(assets.info(plain)).not.toHaveProperty("warnings");
});

test("reload replaces the data in place under the same Handle", async () => {
  const files: Record<string, string> = { "a.txt": "old" };
  const { app, assets, events } = await appWith({
    id: "game.files",
    prefix: "",
    read: async (path) => new TextEncoder().encode(files[path]),
  });
  const a = assets.load("game.text:a.txt");
  await assets.settled();
  app.step(0);

  files["a.txt"] = "new";
  expect(assets.reload("game.text:a.txt")).toBe(a);
  await assets.settled();
  expect(assets.get(a)).toBe("old");
  app.step(0);
  expect(assets.get(a)).toBe("new");
  expect(events).toEqual(["loaded 1", "reloaded 1"]);
});

test("settled waits for the Assets a loading Asset depends on, and theirs", async () => {
  // Each file lists the Assets it depends on.
  const list: AssetKind<number[]> = {
    id: "game.list",
    decode: (bytes, ctx) =>
      new TextDecoder()
        .decode(bytes)
        .split(" ")
        .filter(Boolean)
        .map((ref) => ctx.load(ref)),
  };
  const files = { "a.txt": "game.list:b.txt", "b.txt": "game.list:c.txt", "c.txt": "" };
  const { app, assets, events } = await appWith(
    slow(files, { "a.txt": 5, "b.txt": 10, "c.txt": 5 }),
    list,
  );
  assets.load("game.list:a.txt");
  await assets.settled();
  app.step(0);
  expect(events).toEqual(["loaded 1", "loaded 2", "loaded 3"]);
  expect(assets.get(1)).toEqual([2]);
});

test("a release takes effect at the start of the next Step and writes a released event", async () => {
  const { app, assets, events } = await appWith(memoryAssetSource("game.files", { "a.txt": "a" }));
  const a = assets.load("game.text:a.txt");
  await assets.settled();
  app.step(0);

  assets.release("game.text:a.txt");
  expect(assets.info(a)).toMatchObject({ state: "ready", generation: 2, pending: true });
  expect(assets.get(a)).toBe("a");

  app.step(0);
  expect(assets.info(a)).toEqual({
    ref: "game.text:a.txt",
    path: "a.txt",
    state: "released",
    generation: 2,
    pending: false,
  });
  expect(assets.get(a)).toBeUndefined();
  expect(events).toEqual(["loaded 1", "released 1"]);
});

test("releasing an Asset again, before or after the release takes effect, changes nothing", async () => {
  const { app, assets, events } = await appWith(memoryAssetSource("game.files", { "a.txt": "a" }));
  const a = assets.load("game.text:a.txt");
  await assets.settled();
  app.step(0);

  assets.release("game.text:a.txt");
  assets.release("game.text:a.txt");
  expect(assets.info(a).generation).toBe(2);
  app.step(0);
  assets.release("game.text:a.txt");
  app.step(0);
  expect(assets.info(a)).toMatchObject({ state: "released", generation: 2, pending: false });
  expect(events).toEqual(["loaded 1", "released 1"]);
});

test("release drops the data but keeps the Handle for the next load", async () => {
  const { app, assets } = await appWith(memoryAssetSource("game.files", { "a.txt": "a" }));
  const a = assets.load("game.text:a.txt");
  await assets.settled();
  app.step(0);

  assets.release("game.text:a.txt");
  app.step(0);
  expect(assets.info(a).state).toBe("released");
  expect(assets.get(a)).toBeUndefined();

  expect(assets.load("game.text:a.txt")).toBe(a);
  await assets.settled();
  app.step(0);
  expect(assets.get(a)).toBe("a");
});

test("a release cancels a load still in flight, dropping its late result and writing one released event", async () => {
  const { app, assets, events } = await appWith(slow({ "a.txt": "a" }, { "a.txt": 5 }));
  const a = assets.load("game.text:a.txt");
  assets.release("game.text:a.txt");
  app.step(0);
  expect(assets.info(a)).toMatchObject({ state: "released", pending: false });
  await assets.settled();
  app.step(0);
  expect(assets.info(a).state).toBe("released");
  expect(assets.get(a)).toBeUndefined();
  expect(events).toEqual(["released 1"]);
});

test("a load before a pending release takes effect undoes it: same Handle and data, no event", async () => {
  const { app, assets, events } = await appWith(memoryAssetSource("game.files", { "a.txt": "a" }));
  const a = assets.load("game.text:a.txt");
  await assets.settled();
  app.step(0);
  const data = assets.get(a);

  assets.release("game.text:a.txt");
  expect(assets.load("game.text:a.txt")).toBe(a);
  expect(assets.info(a)).toMatchObject({ state: "ready", pending: false });
  await assets.settled();
  app.step(0);
  expect(assets.info(a)).toMatchObject({ state: "ready", pending: false });
  expect(assets.get(a)).toBe(data);
  expect(events).toEqual(["loaded 1"]);
});

test("a load undoing a release of a load in flight lets that load take effect", async () => {
  const { app, assets, events } = await appWith(slow({ "a.txt": "a" }, { "a.txt": 5 }));
  const a = assets.load("game.text:a.txt");
  assets.release("game.text:a.txt");
  assets.load("game.text:a.txt");
  await assets.settled();
  app.step(0);
  expect(assets.get(a)).toBe("a");
  expect(events).toEqual(["loaded 1"]);
});

test("reread decodes a ready Asset's source again without changing the Asset or writing an event", async () => {
  const { app, events } = await appWith(memoryAssetSource("game.files", { "a.txt": "hello" }));
  const assets = app.world.resource(AssetsResource) as AssetStore;
  const a = assets.load("game.text:a.txt");
  await assets.settled();
  app.step(0);
  assets.replace(a, "uploaded");

  expect(await assets.reread(a)).toBe("hello");
  app.step(0);
  expect(assets.get(a)).toBe("uploaded");
  expect(assets.info(a)).toEqual({
    ref: "game.text:a.txt",
    path: "a.txt",
    state: "ready",
    generation: 1,
    pending: false,
  });
  expect(events).toEqual(["loaded 1"]);
});

test("reread leaves the Assets its decode refers to as they are: a released one stays released and a pending Release is not undone", async () => {
  const pair: AssetKind<unknown> = {
    id: "game.pair",
    decode: (_, ctx) => [
      ...["a", "b"].map((name) => ctx.load(`game.text:${name}.txt`)),
      ctx.loadInline?.("game.note", { c: 1 }),
    ],
  };
  const note: AssetKind<JsonObject> = {
    id: "game.note",
    decode: (bytes) => JSON.parse(new TextDecoder().decode(bytes)),
    inline: (data) => data,
  };
  const { app, events } = await appWith(
    memoryAssetSource("game.files", { pair: "", "a.txt": "a", "b.txt": "b" }),
    pair,
    note,
  );
  const assets = app.world.resource(AssetsResource) as AssetStore;
  const handle = assets.load("game.pair:pair");
  await assets.settled();
  app.step(0);
  await assets.settled();
  app.step(0);
  const [a, b, c] = assets.get(handle) as [number, number, number];
  const state = () => [a, b, c].map((h) => assets.info(h).state);
  expect(state()).toEqual(["ready", "ready", "ready"]);

  for (const h of [a, c]) assets.release(assets.info(h).ref);
  app.step(0);
  assets.release("game.text:b.txt");
  events.length = 0;
  expect(await assets.reread(handle)).toEqual([a, b, c]);
  await assets.settled();
  app.step(0);
  expect(events).toEqual([`released ${b}`]);
  expect(state()).toEqual(["released", "released", "released"]);
});

test("an anonymous Asset holds the data it was created with, taking effect at the start of the next Step as a load does", async () => {
  const { app, events } = await appWith(memoryAssetSource("game.files", {}));
  const assets = app.world.resource(AssetsResource) as AssetStore;
  const a = assets.create("game.text:#greeting/1", "hello");
  expect(assets.info(a)).toEqual({
    ref: "game.text:#greeting/1",
    state: "loading",
    generation: 1,
    pending: true,
  });
  app.step(0);
  expect(assets.info(a)).toMatchObject({ state: "ready", pending: false });
  expect(assets.get(a)).toBe("hello");
  expect(assets.load("game.text:#greeting/1")).toBe(a);
  assets.replace(a, "hi");
  expect(await assets.reread(a)).toBe("hi");

  // Created again, it takes the new data in place.
  expect(assets.create("game.text:#greeting/1", "hey")).toBe(a);
  app.step(0);
  expect(assets.get(a)).toBe("hey");
  assets.release("game.text:#greeting/1");
  app.step(0);
  expect(assets.info(a).state).toBe("released");
  expect(events).toEqual(["loaded 1", "reloaded 1", "released 1"]);
});

test("only a name after # makes an anonymous Asset, and loading one never created fails at once", async () => {
  const { assets } = await appWith(memoryAssetSource("game.files", { "a.txt": "a" }));
  expect(() => assets.create("game.text:a.txt", "x")).toThrow(
    '"game.text:a.txt" names a source file; an anonymous Asset is "<Asset Kind>:#<name>".',
  );
  expect(() => assets.create("game.text:#a#b", "x")).toThrow('needs one name after "#"');
  expect(() => assets.load("game.text:#nobody")).toThrow(
    'No anonymous Asset "game.text:#nobody" was created.',
  );
});

test("the Assets keep the newest 2000 changes; a cursor before them or past the end reads from the oldest kept", async () => {
  const files = Object.fromEntries(Array.from({ length: 2001 }, (_, i) => [`${i}.txt`, ""]));
  const { app } = await appWith(memoryAssetSource("game.files", files));
  const assets = app.world.resource(AssetsResource) as AssetStore;
  for (let i = 0; i < 2001; i++) assets.load(`game.text:${i}.txt`);
  await assets.settled();
  app.step(0);
  const { events, cursor } = assets.changes(0);
  expect(cursor).toBe(2001);
  expect(events.length).toBe(2000);
  expect(events[0]?.ref).toBe("game.text:1.txt");
  expect(assets.changes(2000).events.map((e) => e.ref)).toEqual(["game.text:2000.txt"]);
  expect(assets.changes(5000)).toEqual({ events, cursor });
});

test("AssetStore entries and refOf map Handles to canonical references across allocation and moves", async () => {
  const { app } = await appWith(
    memoryAssetSource("game.files", { "a.txt": "alpha", "b.txt": "beta" }),
  );
  const store = app.world.resource(AssetsResource) as AssetStore;
  expect(store.entries()).toEqual([]);
  expect(store.refOf(0)).toBeUndefined();
  expect(store.refOf(1)).toBeUndefined();

  const a = store.load("game.text:./a.txt");
  const b = store.load("game.text:b.txt");
  expect(store.entries()).toEqual([
    { handle: a, ref: "game.text:a.txt" },
    { handle: b, ref: "game.text:b.txt" },
  ]);
  expect(store.refOf(a)).toBe("game.text:a.txt");
  expect(store.refOf(b)).toBe("game.text:b.txt");
  expect(store.refOf(b + 1)).toBeUndefined();

  await store.move("a.txt", "renamed.txt");
  expect(store.entries()).toEqual([
    { handle: a, ref: "game.text:renamed.txt" },
    { handle: b, ref: "game.text:b.txt" },
  ]);
  expect(store.refOf(a)).toBe("game.text:renamed.txt");
});

test("AssetStore previewJson decodes authored JSON with one AssetContext and loads each dependency once", async () => {
  const inlineNote: AssetKind<{ text: string }> = {
    id: "game.note",
    decode: (bytes) => JSON.parse(new TextDecoder().decode(bytes)) as { text: string },
    inline: (data) => ({ text: data.text }),
  };
  const material: AssetKind<{ tex: number; note?: number; rough: number }> = {
    id: "game.surface",
    extensions: [".game.surface.toml"],
    author: (json) => new TextEncoder().encode(tomlText(json as JsonObject)),
    decode: (bytes, ctx) => {
      const doc = parseToml(new TextDecoder().decode(bytes)) as unknown as {
        rough: unknown;
        tex?: string;
        note?: { text: string };
      };
      if (typeof doc.rough !== "number") throw new Error("rough must be a number");
      const tex = doc.tex ? ctx.load(doc.tex) : 0;
      const note = doc.note && ctx.loadInline ? ctx.loadInline("game.note", doc.note) : undefined;
      return { rough: doc.rough, tex, ...(note !== undefined && { note }) };
    },
  };
  const { app } = await appWith(
    memoryAssetSource("game.files", { "m.game.surface.toml": "rough = 0.5", "a.txt": "hi" }),
    inlineNote,
    material,
  );
  const store = app.world.resource(AssetsResource) as AssetStore;
  const m = store.load("game.surface:m.game.surface.toml");
  await store.settled();
  app.step(0);

  const loadSpy = vi.spyOn(store, "load");
  const loadInlineSpy = vi.spyOn(store, "loadInline");
  const handle = await store.previewJson("game.surface:./m.game.surface.toml", {
    rough: 0.9,
    tex: "game.text:a.txt",
    note: { text: "inline" },
  });
  expect(handle).toBe(m);
  expect(loadSpy).toHaveBeenCalledTimes(1);
  expect(loadSpy).toHaveBeenCalledWith("game.text:a.txt");
  expect(loadInlineSpy).toHaveBeenCalledTimes(1);

  await store.settled();
  app.step(0);
  const dep = store.lookup("game.text:a.txt");
  const inlineRef = store.entries().find((e) => e.ref.startsWith("game.note:#inline/"));
  expect(dep).toBeDefined();
  expect(inlineRef).toBeDefined();
  expect(store.info(m)).toMatchObject({ state: "ready", generation: 2, previewed: true });
  expect(store.dependsOn(m)).toEqual([dep, inlineRef?.handle]);

  // Invalid ref or failing decode leaves existing and unrequested entries untouched.
  const countBefore = store.entries().length;
  await expect(store.previewJson("game.surface:m.game.surface.toml#part", {})).rejects.toThrow(
    RangeError,
  );
  await expect(store.previewJson("game.text:a.txt", {})).rejects.toThrow(RangeError);
  await expect(
    store.previewJson("game.surface:new.game.surface.toml", { rough: "bad" }),
  ).rejects.toThrow("rough must be a number");
  expect(store.entries().length).toBe(countBefore);
  expect(store.info(m).generation).toBe(2);
});
