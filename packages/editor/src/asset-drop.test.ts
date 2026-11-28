import { expect, test } from "vitest";
import {
  type AssetDropContext,
  assetDropOps,
  assetMutation,
  droppedAsset,
  fileAsset,
} from "./asset-drop.ts";
import type { TreeEntity } from "./entity-tree.ts";
import { enUS } from "./i18n/en-US/index.ts";

const scene = droppedAsset("icicle.scene", "models/hero.vrm#scene");
const levelScene = droppedAsset("icicle.scene", "scenes/level.iscene");
const mesh = droppedAsset("icicle.mesh", "models/hero.vrm#mesh/Body");
const texture = droppedAsset("icicle.texture", "sprites/crate.png");
const material = droppedAsset("icicle.material", "materials/red.imaterial");

const shelf: TreeEntity = { entity: 1, components: ["icicle.Transform"] };
const sprite: TreeEntity = { entity: 2, components: ["icicle.Sprite"] };
const meshed: TreeEntity = { entity: 3, components: ["icicle.MeshRenderer"] };
const instance: TreeEntity = { entity: 4, components: ["icicle.SceneInstance"] };
const madeMesh: TreeEntity = { entity: 5, parent: 4, components: ["icicle.MeshRenderer"] };
const speaker: TreeEntity = { entity: 6, components: ["icicle.Transform", "game.Speaker"] };
const entities = new Map(
  [shelf, sprite, meshed, instance, madeMesh, speaker].map((e) => [e.entity, e]),
);

/** A Component's schema whose fields each reference an Asset of the kind given. */
const takes = (fields: Record<string, string>) => ({
  type: "object",
  properties: Object.fromEntries(
    Object.entries(fields).map(([field, kind]) => [
      field,
      { type: ["string", "null"], pattern: `^(${kind.replaceAll(".", "\\.")}:|$)` },
    ]),
  ),
});
const schemas = {
  "icicle.SceneInstance": takes({ scene: "icicle.scene" }),
  "icicle.MeshRenderer": takes({ mesh: "icicle.mesh", material: "icicle.material" }),
  "icicle.Sprite": takes({ texture: "icicle.texture", material: "icicle.material" }),
  "icicle.Transform": takes({}),
  "game.Speaker": takes({ sound: "game.sound" }),
};

const context = (more: Partial<AssetDropContext> = {}): AssetDropContext => ({
  entities,
  schemas,
  scene: "assets/scenes/main.iscene",
  sceneId: (name) => `${name}-1`,
  ...more,
});
const at = { at: [1, 2, 3] };

test("an Asset dropped takes its reference and its Scene Id base from its path", () => {
  expect(scene).toEqual({
    ref: "icicle.scene:models/hero.vrm#scene",
    kind: "icicle.scene",
    name: "hero",
  });
  expect(droppedAsset("icicle.scene", "models/hero.gltf.glb#scene").name).toBe("hero");
  expect(mesh.name).toBe("Body");
  expect(texture.name).toBe("crate");
  expect(levelScene.name).toBe("level");
  expect(droppedAsset("icicle.texture", "sprites/a b+c.png").name).toBe("a_b_c");
  // A name in another script gives the kind's own name: the default names of new files are translated.
  expect(droppedAsset("icicle.texture", "sprites/草.png").name).toBe("Sprite");
  expect(droppedAsset("icicle.scene", "scenes/新建场景.iscene").name).toBe("Scene");
  expect(droppedAsset("icicle.texture", "sprites/.png").name).toBe("Sprite");
  expect(droppedAsset("icicle.scene", "models/.glb#scene").name).toBe("Scene");
  expect(droppedAsset("icicle.mesh", "models/a.glb#mesh/").name).toBe("Mesh");
});

test("a source file drops itself where it is an Asset, else its model's Scene, else its image", () => {
  expect(fileAsset({ path: "scenes/level.iscene", kind: "icicle.scene", assets: [] })).toEqual(
    levelScene,
  );
  expect(
    fileAsset({
      path: "models/hero.vrm",
      assets: [
        { path: "models/hero.vrm#mesh/Body", kind: "icicle.mesh" },
        { path: "models/hero.vrm#scene", kind: "icicle.scene" },
      ],
    }),
  ).toEqual(scene);
  expect(
    fileAsset({
      path: "sprites/crate.png",
      assets: [{ path: "sprites/crate.png", kind: "icicle.texture" }],
    }),
  ).toEqual(texture);
  expect(
    fileAsset({ path: "notes.txt", assets: [{ path: "notes.txt#x", kind: "icicle.texture" }] }),
  ).toBeUndefined();
});

test("a model's Scene, a Mesh or an image dropped on nothing in the viewport spawns a root at the drop point", () => {
  expect(assetDropOps(scene, { place: at }, context())).toEqual([
    {
      op: "spawn",
      components: {
        "icicle.SceneInstance": { scene: scene.ref },
        "icicle.Transform": { translation: [1, 2, 3] },
      },
      sceneId: "hero-1",
    },
  ]);
  expect(assetDropOps(mesh, { place: at }, context())).toEqual([
    {
      op: "spawn",
      components: {
        "icicle.MeshRenderer": { mesh: mesh.ref },
        "icicle.Transform": { translation: [1, 2, 3] },
      },
      sceneId: "Body-1",
    },
  ]);
  expect(assetDropOps(texture, { place: at }, context())).toEqual([
    {
      op: "spawn",
      components: {
        "icicle.Sprite": { texture: texture.ref },
        "icicle.Transform": { translation: [1, 2, 3] },
      },
      sceneId: "crate-1",
    },
  ]);
});

test("a Scene or a Mesh dropped on an Entity in the viewport still spawns a root at the drop point", () => {
  for (const on of [shelf, meshed, madeMesh]) {
    expect(assetDropOps(mesh, { on: on.entity, place: at }, context())).toEqual(
      assetDropOps(mesh, { place: at }, context()),
    );
  }
});

test("in the tree, an Asset dropped into a row spawns its last child, between rows among them, on nothing a last root", () => {
  expect(assetDropOps(levelScene, { on: 1, place: { parent: 1 } }, context())).toEqual([
    {
      op: "spawn",
      components: {
        "icicle.SceneInstance": { scene: levelScene.ref },
        "icicle.Transform": {},
        "icicle.ChildOf": { parent: 1 },
      },
      sceneId: "level-1",
    },
  ]);
  expect(assetDropOps(levelScene, { place: { parent: 1, before: 3 } }, context())).toEqual([
    {
      op: "spawn",
      components: {
        "icicle.SceneInstance": { scene: levelScene.ref },
        "icicle.Transform": {},
        "icicle.ChildOf": { parent: 1 },
      },
      sceneId: "level-1",
    },
    { op: "reparent", entity: "~0", parent: 1, before: 3 },
  ]);
  expect(assetDropOps(levelScene, { place: { before: 3 } }, context())).toEqual([
    {
      op: "spawn",
      components: { "icicle.SceneInstance": { scene: levelScene.ref }, "icicle.Transform": {} },
      sceneId: "level-1",
    },
    { op: "reparent", entity: "~0", parent: null, before: 3 },
  ]);
  expect(assetDropOps(levelScene, { place: {} }, context())).toEqual([
    {
      op: "spawn",
      components: { "icicle.SceneInstance": { scene: levelScene.ref }, "icicle.Transform": {} },
      sceneId: "level-1",
    },
  ]);
});

test("an image dropped on a Sprite becomes its texture; on anything else it spawns a Sprite as on nothing", () => {
  expect(assetDropOps(texture, { on: 2, place: at }, context())).toEqual([
    { op: "mutate", entity: 2, components: { "icicle.Sprite": { texture: texture.ref } } },
  ]);
  expect(assetDropOps(texture, { on: 1, place: at }, context())).toEqual(
    assetDropOps(texture, { place: at }, context()),
  );
});

test("a Material dropped on a MeshRenderer or a Sprite becomes its material; anywhere else it is refused", () => {
  expect(assetDropOps(material, { on: 3, place: at }, context())).toEqual([
    { op: "mutate", entity: 3, components: { "icicle.MeshRenderer": { material: material.ref } } },
  ]);
  expect(assetDropOps(material, { on: 2, place: { parent: 2 } }, context())).toEqual([
    { op: "mutate", entity: 2, components: { "icicle.Sprite": { material: material.ref } } },
  ]);
  expect(() => assetDropOps(material, { on: 1, place: at }, context())).toThrow(
    enUS.assets.dropNoTarget,
  );
  expect(() => assetDropOps(material, { place: at }, context())).toThrow(enUS.assets.dropNoTarget);
});

test("a change to an Entity a Scene Instance makes, or a child put under it, is refused", () => {
  expect(() => assetDropOps(material, { on: 5, place: at }, context())).toThrow(
    enUS.assets.dropDerived,
  );
  expect(() => assetDropOps(mesh, { on: 5, place: { parent: 5 } }, context())).toThrow(
    enUS.assets.dropDerived,
  );
  expect(() => assetDropOps(mesh, { place: { parent: 4, before: 5 } }, context())).toThrow(
    enUS.assets.dropDerived,
  );
});

test("an Asset whose Component the App lacks is refused", () => {
  const noSprite = context({ schemas: { "icicle.Transform": {}, "icicle.SceneInstance": {} } });
  expect(() => assetDropOps(texture, { place: at }, noSprite)).toThrow(
    enUS.assets.dropMissingComponent({ component: "icicle.Sprite" }),
  );
});

test("the Scene the App has open dropped into itself is refused", () => {
  expect(() =>
    assetDropOps(droppedAsset("icicle.scene", "scenes/main.iscene"), { place: at }, context()),
  ).toThrow(enUS.assets.dropSelf);
});

test("an Asset of another kind drops nothing", () => {
  const clip = droppedAsset("icicle.clip", "anims/walk.glb#clip/Walk");
  expect(assetDropOps(clip, { on: 1, place: at }, context())).toBeUndefined();
});

test("a Material or an image applies to an Entity with a Component that takes it", () => {
  expect(assetMutation(material, sprite, schemas)).toEqual({
    op: "mutate",
    entity: 2,
    components: { "icicle.Sprite": { material: material.ref } },
  });
  expect(assetMutation(texture, meshed, schemas)).toBeUndefined();
  expect(assetMutation(scene, meshed, schemas)).toBeUndefined();
  expect(assetMutation(scene, instance, schemas)).toBeUndefined();
});

test("an Asset dropped on an Entity whose plugin Component has a field of its kind goes into that field", () => {
  const sound = droppedAsset("game.sound", "sfx/hit.ogg");
  expect(assetDropOps(sound, { on: speaker.entity, place: at }, context())).toEqual([
    { op: "mutate", entity: 6, components: { "game.Speaker": { sound: sound.ref } } },
  ]);
  expect(assetDropOps(sound, { on: shelf.entity, place: at }, context())).toBeUndefined();
});

test("a VFX asset dropped on empty space spawns a ParticleSystem Entity, and on one mutates its effect", () => {
  const vfx = droppedAsset("icicle.vfx", "vfx/sparks.ivfx");
  const ps: TreeEntity = { entity: 7, components: ["icicle.ParticleSystem"] };
  const withPs = context({
    entities: new Map([...entities, [ps.entity, ps]]),
    schemas: { ...schemas, "icicle.ParticleSystem": takes({ effect: "icicle.vfx" }) },
  });
  expect(assetDropOps(vfx, { place: at }, withPs)).toEqual([
    {
      op: "spawn",
      components: {
        "icicle.ParticleSystem": { effect: vfx.ref },
        "icicle.Transform": { translation: [1, 2, 3] },
      },
      sceneId: "sparks-1",
    },
  ]);
  expect(assetDropOps(vfx, { on: ps.entity, place: at }, withPs)).toEqual([
    {
      op: "mutate",
      entity: ps.entity,
      components: { "icicle.ParticleSystem": { effect: vfx.ref } },
    },
  ]);
});
