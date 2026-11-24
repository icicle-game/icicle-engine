import {
  type App,
  ChildOf,
  createApp,
  definePlugin,
  type Entity,
  Extract,
  loadScene,
  query,
  saveScene,
  system,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { MeshRenderer, MeshRendererPlugin } from "./mesh-renderer.ts";
import { Sprite, SpritePlugin } from "./sprites.ts";
import { InheritedVisibility, Visibility, VisibilityPlugin } from "./visibility.ts";

async function started(mode: "edit" | "play" = "play") {
  const app = createApp({ plugins: [VisibilityPlugin], mode });
  await app.start();
  return app;
}

const stateOf = (app: App, e: Entity) => app.world.get(e, InheritedVisibility)?.state;

test("a hidden Entity hides its descendants, through a node with no Inherited Visibility of its own", async () => {
  const app = await started();
  const { world } = app;
  const root = world.spawn([Visibility, { mode: "hidden" }], [InheritedVisibility]);
  const group = world.spawn([Transform], [ChildOf, { parent: root }]);
  const child = world.spawn([InheritedVisibility], [ChildOf, { parent: group }]);
  const grandchild = world.spawn([InheritedVisibility], [ChildOf, { parent: child }]);
  const other = world.spawn([InheritedVisibility]);
  app.step(0);
  expect([root, child, grandchild, other].map((e) => stateOf(app, e))).toEqual([
    "hidden",
    "hidden",
    "hidden",
    "visible",
  ]);
});

test("moving under a hidden parent hides, and removing Visibility or setting it back to inherited shows again", async () => {
  const app = await started();
  const { world } = app;
  const parent = world.spawn([Visibility, { mode: "hidden" }]);
  const group = world.spawn([Transform]);
  const child = world.spawn([InheritedVisibility], [ChildOf, { parent: group }]);
  app.step(0);
  expect(stateOf(app, child)).toBe("visible");

  world.insert(group, ChildOf, { parent });
  app.step(0);
  expect(stateOf(app, child)).toBe("hidden");

  world.remove(parent, Visibility);
  app.step(0);
  expect(stateOf(app, child)).toBe("visible");

  world.insert(parent, Visibility, { mode: "hidden" });
  app.step(0);
  expect(stateOf(app, child)).toBe("hidden");
  world.insert(parent, Visibility, { mode: "inherited" });
  app.step(0);
  expect(stateOf(app, child)).toBe("visible");

  world.insert(parent, Visibility, { mode: "hidden" });
  app.step(0);
  // A node with nothing but Transform leaving its hidden parent.
  world.remove(group, ChildOf);
  app.step(0);
  expect(stateOf(app, child)).toBe("visible");
});

test("a Step that changes no Inherited Visibility leaves its Chunks unchanged", async () => {
  let changed = 0;
  const probe = system(
    "acme.probe",
    { q: query([], { changed: [InheritedVisibility] }) },
    ({ q }) => {
      changed = [...q.chunks()].length;
    },
  );
  const Probe = definePlugin({
    name: "acme.probe",
    requires: [VisibilityPlugin],
    build: (app) => void app.addSystems(Extract, [probe]),
  });
  const app = createApp({ plugins: [Probe] });
  await app.start();
  const { world } = app;
  const parent = world.spawn([Visibility, { mode: "hidden" }], [Transform]);
  world.spawn([InheritedVisibility], [Transform], [ChildOf, { parent }]);
  app.step(0);
  expect(changed).toBe(1);
  // Setting Visibility to the value it has walks the Hierarchy but changes no state.
  world.insert(parent, Visibility, { mode: "hidden" });
  world.insert(parent, Transform, { translation: [1, 0, 0] });
  app.step(0);
  expect(changed).toBe(0);
});

test("MeshRenderers and Sprites get Inherited Visibility, visible by default", async () => {
  const app = createApp({ plugins: [MeshRendererPlugin, SpritePlugin] });
  await app.start();
  const mesh = app.world.spawn([MeshRenderer]);
  const sprite = app.world.spawn([Sprite]);
  app.step(0);
  expect([stateOf(app, mesh), stateOf(app, sprite)]).toEqual(["visible", "visible"]);
});

test("a Scene keeps Visibility but not Inherited Visibility, which loading derives again", async () => {
  const app = createApp({ plugins: [MeshRendererPlugin] });
  await app.start();
  const parent = app.world.spawn([Visibility, { mode: "hidden" }]);
  app.world.spawn([MeshRenderer], [ChildOf, { parent }]);
  app.step(0);
  const text = JSON.stringify(saveScene(app.world).scene);
  expect(text).toContain("icicle.Visibility");
  expect(text).not.toContain("icicle.InheritedVisibility");

  const fresh = createApp({ plugins: [MeshRendererPlugin] });
  await fresh.start();
  const loaded = loadScene(fresh.world, JSON.parse(text));
  fresh.step(0);
  expect(loaded.map((e) => fresh.world.get(e, Visibility)?.mode)).toEqual(["hidden", undefined]);
  expect(stateOf(fresh, loaded[1] as Entity)).toBe("hidden");
});

test("the World Hash covers Visibility but not Inherited Visibility, and Edit Mode Steps keep it", async () => {
  const app = await started("edit");
  const { world } = app;
  const parent = world.spawn([Visibility, { mode: "inherited" }]);
  const child = world.spawn([InheritedVisibility], [ChildOf, { parent }]);
  app.step(0);
  const shown = worldHash(world).hash;
  world.insert(parent, Visibility, { mode: "hidden" });
  const hidden = worldHash(world).hash;
  expect(hidden).not.toBe(shown);
  for (let i = 0; i < 100; i++) app.step(1 / 60);
  expect(stateOf(app, child)).toBe("hidden");
  expect(worldHash(world).hash).toBe(hidden);
});
