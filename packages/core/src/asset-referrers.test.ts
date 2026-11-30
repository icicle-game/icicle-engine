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
import { assetReferrers, cascadeRelease, unreferencedAssets } from "./asset-referrers.ts";
import { array, ComponentKind, defineComponent, f32 } from "./component.ts";
import { definePlugin } from "./plugin.ts";
import { defineResource, ResourceKind } from "./resource.ts";
import { SceneId } from "./scene-id.ts";
import { SceneInstance } from "./scene-instance.ts";
import { tomlText } from "./toml.ts";

const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => new TextDecoder().decode(bytes),
};

const Label = defineComponent("game.Label", { text: asset("game.text") });
const Pages = defineComponent("game.Pages", { size: f32, pages: array(asset("game.text"), 3) });
const Theme = defineResource("game.Theme", { font: asset("game.text") });

/** Lists, a line each, the references of the Assets it loads with it. */
const list: AssetKind<string[]> = {
  id: "game.list",
  decode(bytes, ctx) {
    const refs = new TextDecoder().decode(bytes).split("\n");
    for (const ref of refs) ctx.load(ref);
    return refs;
  },
};

async function gameApp(files = memoryAssetSource("game.files", {})) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Label).add(ComponentKind, Pages).add(ResourceKind, Theme);
      app.add(AssetSourceKind, files).add(AssetKindKind, text).add(AssetKindKind, list);
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  return app;
}

test("an Asset's referrers are the Entity fields, array items and Resource fields holding it, by Entity", async () => {
  const app = await gameApp();
  const [a, b] = [app.assets.load("game.text:a.txt"), app.assets.load("game.text:b.txt")];
  // Spawned so that Archetype order differs from Entity order.
  const paged = app.world.spawn([Pages, { size: 1, pages: [b, a, a] }]);
  const labeled = app.world.spawn([SceneId, "sign"], [Label, { text: a }]);
  const both = app.world.spawn([Pages, { size: 1, pages: [0, 0, 0] }], [Label, { text: b }]);
  const late = app.world.spawn([Pages, { size: 2, pages: [0, 0, a] }]);
  app.world.insert(both, Pages, { size: 1, pages: [0, a, 0] });
  app.world.insertResource(Theme, { font: a });
  app.world.spawn([Label, { text: 0 }]);

  expect(assetReferrers(app.world, a)).toEqual([
    { entity: paged, component: "game.Pages", field: "pages" },
    { entity: labeled, sceneId: "sign", component: "game.Label", field: "text" },
    { entity: both, component: "game.Pages", field: "pages" },
    { entity: late, component: "game.Pages", field: "pages" },
    { resource: "game.Theme", field: "font" },
  ]);
});

test("Entities in a Scene Instance's subtree refer to Assets too, as does the Scene that loaded them", async () => {
  const sign = tomlText({
    format: "icicle.scene@1",
    components: { "game.Label": 1 },
    entities: [{ id: "Board", components: { "game.Label": { text: "game.text:a.txt" } } }],
  });
  const app = await gameApp(memoryAssetSource("game.files", { "sign.scene.toml": sign }));
  const scene = app.assets.load("icicle.scene:sign.scene.toml");
  const instance = app.world.spawn([SceneId, "left"], [SceneInstance, { scene }]);
  await app.assets.settled();
  app.step(0);
  const [board] = app.world.children(instance);

  expect(assetReferrers(app.world, scene)).toEqual([
    { entity: instance, sceneId: "left", component: "icicle.SceneInstance", field: "scene" },
  ]);
  expect(assetReferrers(app.world, app.assets.load("game.text:a.txt"))).toEqual([
    { entity: board, sceneId: "left/Board", component: "game.Label", field: "text" },
    { asset: "icicle.scene:sign.scene.toml" },
  ]);
});

test("an Asset's referrers include each Asset whose data loaded it, for as long as that data stays", async () => {
  const files = memoryAssetSource("game.files", {
    "x.list": "game.text:a.txt\ngame.text:b.txt",
    "y.list": "game.text:a.txt",
  });
  const app = await gameApp(files);
  const [y, x] = [app.assets.load("game.list:y.list"), app.assets.load("game.list:x.list")];
  await app.assets.settled();
  app.step(0);
  const a = app.assets.load("game.text:a.txt");
  expect(assetReferrers(app.world, a)).toEqual([
    { asset: "game.list:x.list" },
    { asset: "game.list:y.list" },
  ]);

  await files.write?.("x.list", new TextEncoder().encode("game.text:b.txt"));
  app.assets.reload("game.list:x.list");
  app.assets.release("game.list:y.list");
  await app.assets.settled();
  expect(assetReferrers(app.world, a)).toHaveLength(2);
  app.step(0);
  expect([x, y].map((h) => app.assets.info(h).state)).toEqual(["ready", "released"]);
  expect(assetReferrers(app.world, a)).toEqual([]);
});

test("the unreferenced Assets are the ready ones nothing refers to, of one kind if given, by reference", async () => {
  const files = memoryAssetSource("game.files", {
    "x.list": "game.text:a.txt",
    "y.list": "game.text:b.txt",
    "a.txt": "a",
    "b.txt": "b",
    "c.txt": "c",
    "d.txt": "d",
    "e.txt": "e",
  });
  const app = await gameApp(files);
  for (const n of ["e", "d", "c"]) app.assets.load(`game.text:${n}.txt`);
  app.assets.load("game.list:y.list");
  app.assets.load("game.list:x.list");
  app.assets.load("game.text:missing.txt");
  await app.assets.settled();
  app.step(0);
  app.world.spawn([Label, { text: app.assets.load("game.text:c.txt") }]);
  app.assets.release("game.text:d.txt");
  app.assets.load("game.text:late.txt");
  app.step(0);

  expect(unreferencedAssets(app.world)).toEqual([
    "game.list:x.list",
    "game.list:y.list",
    "game.text:e.txt",
  ]);
  expect(unreferencedAssets(app.world, "game.text")).toEqual(["game.text:e.txt"]);
});

test("a cascade release also releases the dependencies only the released Assets refer to, and keeps the rest", async () => {
  const files = memoryAssetSource("game.files", {
    "m.list":
      "game.text:a.txt\ngame.list:n.list\ngame.text:shared.txt\ngame.text:drawn.txt\ngame.text:font.txt",
    "n.list": "game.text:b.txt\ngame.text:a.txt",
    "other.list": "game.text:shared.txt",
    ...Object.fromEntries(["a", "b", "shared", "drawn", "font"].map((n) => [`${n}.txt`, n])),
  });
  const app = await gameApp(files);
  app.assets.load("game.list:m.list");
  app.assets.load("game.list:other.list");
  await app.assets.settled();
  app.step(0);
  app.world.spawn([Label, { text: app.assets.load("game.text:drawn.txt") }]);
  app.world.insertResource(Theme, { font: app.assets.load("game.text:font.txt") });

  expect(cascadeRelease(app.world, "game.list:./m.list")).toEqual([
    "game.list:m.list",
    "game.list:n.list",
    "game.text:a.txt",
    "game.text:b.txt",
  ]);
  expect(cascadeRelease(app.world, "game.list:m.list")).toEqual([]);
  app.step(0);
  const store = app.world.resource(AssetsResource) as AssetStore;
  const state = (ref: string) => store.info(store.lookup(ref) as number).state;
  expect(["m.list", "n.list", "other.list"].map((f) => state(`game.list:${f}`))).toEqual([
    "released",
    "released",
    "ready",
  ]);
  expect(["a", "b", "shared", "drawn", "font"].map((n) => state(`game.text:${n}.txt`))).toEqual([
    "released",
    "released",
    "ready",
    "ready",
    "ready",
  ]);
});
