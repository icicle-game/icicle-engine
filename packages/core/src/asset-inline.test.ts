import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  asset,
  memoryAssetSource,
} from "./asset.ts";
import { array, ComponentKind, defineComponent, type JsonValue } from "./component.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { defineResource, ResourceKind } from "./resource.ts";
import { loadScene, saveScene, worldHash } from "./scene.ts";
import { SceneId } from "./scene-id.ts";
import { SceneInstance } from "./scene-instance.ts";
import { tomlText } from "./toml.ts";
import { SceneError } from "./value-codec.ts";

interface NoteData {
  readonly text: string;
  /** A text Asset the note loads with it. */
  readonly see?: string;
}

/** Notes are JSON; a Scene holds an anonymous one inline as that JSON. */
const note: AssetKind<NoteData> = {
  id: "game.note",
  decode(bytes, ctx) {
    const json = JSON.parse(new TextDecoder().decode(bytes));
    if (typeof json?.text !== "string") throw new Error("text: must be a string");
    if (json.see === undefined) return { text: json.text };
    ctx.load(json.see);
    return { text: json.text, see: json.see };
  },
  inline: (data) => ({ ...data }),
};

/** Text has no inline JSON. */
const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => new TextDecoder().decode(bytes),
};

const Note = defineComponent("game.Note", {
  note: asset("game.note"),
  more: array(asset("game.note"), 2),
});
const Label = defineComponent("game.Label", { lines: array(array(asset("game.text"), 2), 2) });
const Theme = defineResource("game.Theme", { note: asset("game.note"), font: asset("game.text") });

const crate = {
  format: "icicle.scene@1",
  components: { "game.Note": 1 },
  entities: [{ id: "lid", components: { "game.Note": { note: { text: "inside" } } } }],
};

async function noteApp(replaceNote?: AssetKind) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(
          AssetSourceKind,
          memoryAssetSource("game.files", {
            "a.txt": "A",
            "crate.scene.toml": tomlText(crate),
          }),
        )
        .add(AssetKindKind, note as AssetKind)
        .add(AssetKindKind, text as AssetKind)
        .add(ComponentKind, Note)
        .add(ComponentKind, Label)
        .add(ResourceKind, Theme);
      if (replaceNote) app.replace(AssetKindKind, "game.note", replaceNote);
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  return app;
}

test("a Scene holds an anonymous Asset inline, and loading it creates an Asset of the same data and World Hash", async () => {
  const app = await noteApp();
  const a = app.assets.create("game.note:#greeting", { text: "hi" });
  app.world.spawn([Note, { note: a, more: [0, a] }]);
  const { scene } = saveScene(app.world);
  expect(scene.entities.map((e) => e.components)).toEqual([
    { "game.Note": { note: { text: "hi" }, more: [null, { text: "hi" }] } },
  ]);

  const other = await noteApp();
  const [e] = loadScene(other.world, JSON.parse(JSON.stringify(scene)));
  const loaded = other.world.get(e as number, Note) as { note: number; more: number[] };
  expect(loaded.more).toEqual([0, loaded.note]);
  expect(other.assets.info(loaded.note).ref).toMatch(/^game\.note:#/);
  expect(worldHash(other.world).hash).toBe(worldHash(app.world).hash);
  other.step(0);
  expect(other.assets.get(loaded.note)).toEqual({ text: "hi" });
});

test("the World Hash counts an anonymous Asset by its content, whatever its name or Handle", async () => {
  const hashOf = async (name: string, text: string, before = 0) => {
    const app = await noteApp();
    for (let i = 0; i < before; i++) app.assets.create(`game.note:#other/${i}`, { text: "x" });
    app.world.spawn([Note, { note: app.assets.create(`game.note:#${name}`, { text }) }]);
    return { app, hash: worldHash(app.world).hash };
  };
  const { app, hash } = await hashOf("a", "hi");
  expect((await hashOf("b", "hi", 2)).hash).toBe(hash);
  expect((await hashOf("a", "bye")).hash).not.toBe(hash);

  // Created again or replaced, the new content counts.
  app.assets.create("game.note:#a", { text: "bye" });
  expect(worldHash(app.world).hash).not.toBe(hash);
  app.step(0);
  const stepped = worldHash(app.world).hash;
  const store = app.world.resource(AssetsResource) as AssetStore;
  store.replace(1, { text: "hi" });
  expect(worldHash(app.world).hash).not.toBe(stepped);
  store.replace(1, { text: "bye" });
  expect(worldHash(app.world).hash).toBe(stepped);
});

test("saving fails at the field path of an anonymous Asset whose kind cannot be inline", async () => {
  const app = await noteApp();
  const font = app.assets.create("game.text:#font", "serif");
  app.world.spawn([Note, {}]);
  const e = app.world.spawn([
    Label,
    {
      lines: [
        [0, 0],
        [0, font],
      ],
    },
  ]);
  expect(() => saveScene(app.world)).toThrow(
    new SceneError(
      "entities[1].components.game.Label.lines[1][1]",
      'refers to the anonymous Asset "game.text:#font", which a Scene cannot hold inline',
    ),
  );
  app.world.despawn(e);
  app.world.insertResource(Theme, { note: 0, font });
  const client = createInspectionClient(serveInspection(app));
  expect(await client.call("scene.save").catch((x: unknown) => x)).toMatchObject({
    kind: "icicle.bad_state",
    path: "resources.game.Theme.font",
  });

  // A released anonymous Asset has no data left to hold inline.
  app.world.insertResource(Theme, {
    note: app.assets.create("game.note:#n", { text: "n" }),
    font: 0,
  });
  expect(saveScene(app.world).scene.resources?.["game.Theme"]).toEqual({ note: { text: "n" } });
  app.assets.release("game.note:#n");
  app.step(0);
  expect(() => saveScene(app.world)).toThrow(
    'resources.game.Theme.note refers to the anonymous Asset "game.note:#n", which a Scene cannot hold inline',
  );
});

test("scene.save and scene.load carry a Resource's anonymous Asset inline, with the Assets it loads", async () => {
  const app = await noteApp();
  const client = createInspectionClient(serveInspection(app));
  const note = app.assets.create("game.note:#n", { text: "hi", see: "game.text:a.txt" });
  app.world.insertResource(Theme, { note, font: 0 });
  const saved = await client.call("world.hash");
  const { scene } = await client.call("scene.save");
  expect(scene?.resources?.["game.Theme"]).toEqual({
    note: { text: "hi", see: "game.text:a.txt" },
  });

  const other = await noteApp();
  const otherClient = createInspectionClient(serveInspection(other));
  await otherClient.call("scene.load", { scene, mode: "replace" });
  expect(await otherClient.call("world.hash")).toEqual(saved);
  const loaded = other.world.resource(Theme).note;
  await other.assets.settled();
  other.step(0);
  expect(other.assets.get(loaded)).toEqual({ text: "hi", see: "game.text:a.txt" });
  const [see] = other.assets.dependsOn(loaded);
  expect(other.assets.info(see as number)).toMatchObject({
    ref: "game.text:a.txt",
    state: "ready",
  });
});

test("an inline Asset that does not decode, or of a kind that cannot be inline, fails scene.load at its path and leaves the World as it was", async () => {
  const app = await noteApp();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.spawn_entity", { components: { "game.Note": {} } });
  const before = await client.call("world.hash");
  const load = (components: Record<string, JsonValue>) =>
    client
      .call("scene.load", {
        scene: {
          format: "icicle.scene@1",
          components: { "game.Note": 1, "game.Label": 1 },
          entities: [
            { id: "ok", components: { "game.Note": { note: { text: "fine" } } } },
            { id: "bad", components },
          ],
        },
        mode: "replace",
      })
      .catch((e: unknown) => e);
  expect(await load({ "game.Note": { more: [null, { text: 3 }] } })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "scene.entities[1].components.game.Note.more[1]",
    message:
      'Invalid params: "scene.entities[1].components.game.Note.more[1]" text: must be a string.',
  });
  expect(
    await load({
      "game.Label": {
        lines: [
          [null, { text: "x" }],
          [null, null],
        ],
      },
    }),
  ).toMatchObject({
    kind: "icicle.invalid_params",
    path: "scene.entities[1].components.game.Label.lines[0][1]",
    message:
      'Invalid params: "scene.entities[1].components.game.Label.lines[0][1]" cannot hold a "game.text" Asset inline.',
  });
  expect(await client.call("world.hash")).toEqual(before);
  expect((app.world.resource(AssetsResource) as AssetStore).entries()).toEqual([]);
});

test("a Scene Instance's subtree, anonymous Assets included, stays out of the Scene and the World Hash", async () => {
  const app = await noteApp();
  const scene = app.assets.load("icicle.scene:crate.scene.toml");
  app.world.spawn([SceneId, "box"], [SceneInstance, { scene }]);
  await app.assets.settled();
  app.step(0);
  const lid = app.world.sceneIds.get("box/lid");
  const inside = (app.world.get(lid as number, Note) as { note: number }).note;
  expect(app.assets.info(inside).ref).toMatch(/^game\.note:#inline\//);
  const hash = worldHash(app.world).hash;
  // Even an anonymous Asset no Scene can hold inline.
  const t = app.assets.create("game.text:#t", "t");
  app.world.insert(lid as number, Label, {
    lines: [
      [t, 0],
      [0, 0],
    ],
  });
  expect(saveScene(app.world).scene.entities).toEqual([
    {
      id: "box",
      components: { "icicle.SceneInstance": { scene: "icicle.scene:crate.scene.toml" } },
    },
  ]);
  expect(worldHash(app.world).hash).toBe(hash);
});

test("the Asset Kind decides what a Scene holds inline, and replacing it in the Registry changes that", async () => {
  const shouting: AssetKind<NoteData> = {
    ...note,
    inline: ({ text }) => ({ text: text.toUpperCase() }),
  };
  const app = await noteApp(shouting as AssetKind);
  app.world.spawn([Note, { note: app.assets.create("game.note:#n", { text: "hi" }) }]);
  expect(saveScene(app.world).scene.entities[0]?.components).toEqual({
    "game.Note": { note: { text: "HI" } },
  });
});

test("scene.schema lets an asset field hold its Asset inline only when its kind can", async () => {
  const client = createInspectionClient(serveInspection(await noteApp()));
  const schema = (await client.call("scene.schema")) as {
    properties: {
      entities: {
        items: {
          properties: {
            components: { properties: Record<string, { properties: Record<string, unknown> }> };
          };
        };
      };
    };
  };
  const { components } = schema.properties.entities.items.properties;
  const ref = (kind: string) => ({ type: ["string", "null"], pattern: `^(game\\.${kind}:|$)` });
  expect(components.properties["game.Note"]?.properties.more).toMatchObject({
    items: { anyOf: [ref("note"), { type: "object" }] },
  });
  expect(components.properties["game.Label"]?.properties.lines).toMatchObject({
    items: { items: ref("text") },
  });
});
