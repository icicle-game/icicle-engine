import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  AssetSourceKind,
  asset,
  memoryAssetSource,
} from "./asset.ts";
import {
  array,
  ComponentKind,
  defineComponent,
  defineObjectComponent,
  defineTag,
  entity,
  enumOf,
  f32,
  fixedString,
  type JsonObject,
  type JsonValue,
  u32,
} from "./component.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin, type HostFiles } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { SceneId } from "./scene-id.ts";
import { Rng } from "./time.ts";
import { parseToml, tomlText } from "./toml.ts";
import { NO_ENTITY } from "./value-codec.ts";

/** Notes are JSON; a Scene holds an anonymous one inline as that JSON. */
const note: AssetKind<{ text: string }> = {
  id: "game.note",
  decode: (bytes) => ({ text: JSON.parse(new TextDecoder().decode(bytes)).text }),
  inline: (data) => ({ ...data }),
};
const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => new TextDecoder().decode(bytes),
};

const Body = defineComponent("game.Body", {
  mass: f32,
  count: u32,
  mode: enumOf("walk", "fly"),
  name: fixedString(8),
});
const Links = defineComponent("game.Links", { target: entity, others: array(entity, 3) });
const Clips = defineComponent("game.Clips", {
  clip: asset("game.text"),
  more: array(asset("game.text"), 3),
});
const Note = defineComponent("game.Note", { note: asset("game.note") });
const Player = defineTag("game.Player");
const Bag = defineObjectComponent<JsonValue>("game.Bag", {
  serialize: { save: (v) => v, load: (json) => json },
});

async function sceneApp(sources: Record<string, string> = {}) {
  const files = new Map<string, Uint8Array>();
  const hostFiles: HostFiles = {
    read: async (path) => files.get(path) ?? Promise.reject(new Error(`No file "${path}".`)),
    write: async (path, bytes) => void files.set(path, bytes),
    list: async () => [...files.keys()],
  };
  const source = memoryAssetSource("game.files", { "a.txt": "A", "b.txt": "B", ...sources });
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(AssetSourceKind, source)
        .add(AssetKindKind, note as AssetKind)
        .add(AssetKindKind, text as AssetKind);
      for (const c of [Body, Links, Clips, Note, Player, Bag]) app.add(ComponentKind, c);
    },
  });
  const app = createApp({
    plugins: [InspectionPlugin, game],
    host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1, files: hostFiles },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const read = (path: string) => new TextDecoder().decode(files.get(path));
  const put = (path: string, text: string) => files.set(path, new TextEncoder().encode(text));
  const asset = async (path: string) => new TextDecoder().decode(await source.read(path));
  return { app, client, read, put, asset };
}

/** The canonical text of the World the first test builds, with every kind of field. */
const everyField = `format = "icicle.scene@1"

[components]
"game.Bag" = 1
"game.Body" = 1
"game.Clips" = 1
"game.Links" = 1
"game.Note" = 1
"game.Player" = 1

[resourceVersions]
"icicle.FixedTime" = 1
"icicle.Rng" = 1
"icicle.Time" = 1

[resources."icicle.FixedTime"]
step = 0.016666668
maxSteps = 4

[resources."icicle.Rng"]
state = 7

[resources."icicle.Time"]

[[entities]]
id = "camera"

[entities.components."game.Body"]
mass = 2.5
count = 3
mode = "fly"
name = "héllo"

[entities.components."game.Player"]

[[entities]]
id = "dancer"

[entities.components."game.Clips"]
clip = "game.text:a.txt"
more = ["game.text:b.txt", "", ""]

[entities.components."game.Links"]
target = "camera"
others = ["camera", "", "dancer"]

[[entities]]
id = "crate"

[entities.components."game.Body"]

[entities.components."game.Note".note]
text = "inside"

[[entities]]
id = "bag"

[entities.components."game.Bag"]
items = [1, "two"]

[entities.components."game.Bag".meta]
k = true
`;

test("scene.save writes a World of every kind of field as the canonical Scene text, and scene.load brings back its World Hash", async () => {
  const { app, client, read } = await sceneApp();
  const w = app.world;
  const camera = w.spawn(
    [SceneId, "camera"],
    [Body, { mass: 2.5, count: 3, mode: "fly", name: "héllo" }],
    [Player, {}],
  );
  const dancer = w.spawn([SceneId, "dancer"]);
  w.insert(dancer, Links, { target: camera, others: [camera, NO_ENTITY, dancer] });
  const a = app.assets.load("game.text:a.txt");
  const b = app.assets.load("game.text:b.txt");
  w.insert(dancer, Clips, { clip: a, more: [b, 0, 0] });
  const inside = app.assets.create("game.note:#inside", { text: "inside" });
  w.spawn([SceneId, "crate"], [Note, { note: inside }], [Body, {}]);
  w.spawn([SceneId, "bag"], [Bag, { items: [1, "two"], meta: { k: true } }]);
  w.insertResource(Rng, { state: 7 });
  const saved = await client.call("world.hash");

  const path = "scenes/every.scene.toml";
  expect(await client.call("scene.save", { path })).toEqual({ path, uncovered: [] });
  expect(read(path)).toBe(everyField);

  await client.call("world.spawn_entity", { components: {} });
  await client.call("scene.load", { path, mode: "replace" });
  expect(await client.call("world.hash")).toEqual(saved);
  const clips = await client.call("world.get_components", {
    entity: "dancer",
    components: ["game.Clips", "game.Links"],
  });
  expect(clips.components).toMatchObject({
    "game.Clips": { clip: "game.text:a.txt", more: ["game.text:b.txt", null, null] },
    "game.Links": { others: [expect.any(Number), NO_ENTITY, expect.any(Number)] },
  });
});

test("an f32 of -0, NaN or Infinity goes through a Scene file and back with the same World Hash", async () => {
  const { app, client, read } = await sceneApp();
  app.world.spawn([SceneId, "odd"], [Body, { mass: -0 }]);
  app.world.spawn([SceneId, "nan"], [Body, { mass: Number.NaN }]);
  app.world.spawn([SceneId, "far"], [Body, { mass: Number.NEGATIVE_INFINITY }]);
  const saved = await client.call("world.hash");
  await client.call("scene.save", { path: "odd.scene.toml" });
  expect(read("odd.scene.toml")).toContain("mass = -0.0\n");
  expect(read("odd.scene.toml")).toContain("mass = nan\n");
  expect(read("odd.scene.toml")).toContain("mass = -inf\n");

  await client.call("scene.load", { path: "odd.scene.toml", mode: "replace" });
  expect(await client.call("world.hash")).toEqual(saved);
});

test("an Entity field with no target is left out of the file and loads with no target, as does one a hand-written Scene leaves out", async () => {
  const { app, client, read, put } = await sceneApp();
  const none: [number, number, number] = [NO_ENTITY, NO_ENTITY, NO_ENTITY];
  app.world.spawn([SceneId, "loner"], [Links, { target: NO_ENTITY, others: none }]);
  await client.call("scene.save", { path: "loner.scene.toml" });
  expect(read("loner.scene.toml")).not.toContain("target");

  put(
    "plain.scene.toml",
    tomlText({
      format: "icicle.scene@1",
      components: { "game.Links": 1 },
      entities: [{ id: "a" }, { id: "loner", components: { "game.Links": {} } }],
    }),
  );
  for (const path of ["loner.scene.toml", "plain.scene.toml"]) {
    await client.call("scene.load", { path, mode: "replace" });
    const { components } = await client.call("world.get_components", { entity: "loner" });
    expect(components["game.Links"]).toEqual({ target: NO_ENTITY, others: none });
  }
});

test("scene.save to a path fails with icicle.bad_state at an Object Component's null array item, which a Scene file cannot hold", async () => {
  const { app, client } = await sceneApp();
  app.world.spawn([SceneId, "bag"], [Bag, { items: [1, null] }]);
  expect(
    await client.call("scene.save", { path: "bag.scene.toml" }).catch((e: unknown) => e),
  ).toMatchObject({ kind: "icicle.bad_state", path: "entities[0].components.game.Bag.items[1]" });
});

test("a Scene file that is not TOML fails scene.load at path, and fails its Asset, with the line and column", async () => {
  const broken = 'format = "icicle.scene@1"\nformat = 2\n';
  const { app, client, put } = await sceneApp({ "broken.scene.toml": broken });
  put("broken.scene.toml", broken);
  expect(
    await client
      .call("scene.load", { path: "broken.scene.toml", mode: "replace" })
      .catch((e: unknown) => e),
  ).toMatchObject({
    kind: "icicle.invalid_params",
    path: "path",
    message: expect.stringMatching(/broken\.scene\.toml.*line 2, column 1/),
  });

  const scene = app.assets.load("icicle.scene:broken.scene.toml");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.info(scene)).toMatchObject({
    state: "failed",
    error: expect.stringMatching(/line 2, column 1/),
  });
});

test("a Scene Asset reads a TOML file, and a JSON one fails", async () => {
  const scene = {
    format: "icicle.scene@1",
    components: { "game.Clips": 1, "game.Note": 1 },
    entities: [
      {
        id: "a",
        components: {
          "game.Clips": { clip: "game.text:a.txt" },
          "game.Note": { note: { text: "inside" } },
        },
      },
    ],
  };
  const toml = [
    'format = "icicle.scene@1"',
    "",
    "[components]",
    '"game.Clips" = 1',
    '"game.Note" = 1',
    "",
    "[[entities]]",
    'id = "a"',
    "",
    '[entities.components."game.Clips"]',
    'clip = "game.text:a.txt"',
    "",
    '[entities.components."game.Note".note]',
    'text = "inside"',
    "",
  ].join("\n");
  const { app } = await sceneApp({ "a.scene.toml": JSON.stringify(scene), "b.scene.toml": toml });
  const a = app.assets.load("icicle.scene:a.scene.toml");
  const b = app.assets.load("icicle.scene:b.scene.toml");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.info(b).state).toBe("ready");
  expect(app.assets.get(b)).toEqual(scene);
  expect(app.assets.info(a)).toMatchObject({ state: "failed" });
});

/** Where `value` breaks `schema`, for the JSON Schema keywords scene.schema uses. */
function violations(schema: JsonObject, value: unknown, at = ""): string[] {
  const types = schema.type === undefined ? [] : [schema.type].flat();
  const typeOf = (v: unknown) =>
    v === null ? "null" : Array.isArray(v) ? "array" : Number.isInteger(v) ? "integer" : typeof v;
  const t = typeOf(value);
  if (types.length > 0 && !types.includes(t) && !(t === "integer" && types.includes("number")))
    return [`${at}: is ${t}`];
  if ("const" in schema && schema.const !== value) return [`${at}: is not the const`];
  if (Array.isArray(schema.enum) && !schema.enum.includes(value as JsonValue))
    return [`${at}: is not in the enum`];
  if (Array.isArray(schema.anyOf))
    return (schema.anyOf as JsonObject[]).some((s) => violations(s, value, at).length === 0)
      ? []
      : [`${at}: matches no anyOf branch`];
  if (typeof value === "string" && typeof schema.pattern === "string")
    return new RegExp(schema.pattern).test(value) ? [] : [`${at}: breaks ${schema.pattern}`];
  if (Array.isArray(value))
    return value.flatMap((v, i) => violations(schema.items as JsonObject, v, `${at}[${i}]`));
  if (t !== "object") return [];
  const object = value as JsonObject;
  const properties = (schema.properties ?? {}) as Record<string, JsonObject>;
  return [
    ...((schema.required ?? []) as string[])
      .filter((k) => !(k in object))
      .map((k) => `${at}.${k}: is missing`),
    ...Object.entries(object).flatMap(([k, v]) =>
      properties[k]
        ? violations(properties[k], v, `${at}.${k}`)
        : schema.additionalProperties === false
          ? [`${at}.${k}: is not allowed`]
          : [],
    ),
  ];
}

test("scene.schema accepts a Scene read from its TOML file, holes and all", async () => {
  const { client } = await sceneApp();
  const schema = (await client.call("scene.schema")) as JsonObject;
  expect(violations(schema, parseToml(everyField))).toEqual([]);
  expect(violations(schema, { ...parseToml(everyField), extra: 1 })).toEqual([
    ".extra: is not allowed",
  ]);
});

test("asset.write of a .scene.toml writes the canonical Scene text of the given JSON", async () => {
  const { client, asset } = await sceneApp();
  await client.call("asset.write", {
    path: "scenes/new.scene.toml",
    json: {
      entities: [{ id: "x", components: { "game.Body": { mass: 1 } } }],
      components: { "game.Body": 1 },
      format: "icicle.scene@1",
    },
  });
  expect(await asset("scenes/new.scene.toml")).toBe(
    [
      'format = "icicle.scene@1"',
      "",
      "[components]",
      '"game.Body" = 1',
      "",
      "[[entities]]",
      'id = "x"',
      "",
      '[entities.components."game.Body"]',
      "mass = 1.0",
      "",
    ].join("\n"),
  );
});
