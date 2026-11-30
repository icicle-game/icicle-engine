import {
  AssetKindKind,
  ComponentKind,
  defineComponent,
  definePlugin,
  type ImportContext,
  ImporterKind,
  type JsonObject,
  type JsonValue,
  type Plugin,
  parseToml,
  schema,
  tomlText,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { type ProjectEditor, projectEditor } from "./project-editor.fixture.ts";

/** A camera at (0, 2, 5) looking down -Z: the column-major view matrix only translates. */
const sceneView = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, -2, -5, 1];
const sceneProjection = (() => {
  const [n, f, y] = [0.1, 100, 1 / Math.tan(Math.PI / 8)];
  return [y, 0, 0, 0, 0, y, 0, 0, 0, 0, n / (f - n), -1, 0, 0, (n * f) / (f - n), 0];
})();
/** What the Game Apps' renderers answer, for Apps without a GPU. */
const renderAnswers: Readonly<Record<string, (params: JsonObject) => unknown>> = {
  "render.view_info": () => ({
    views: [{ id: "camera-1", window: "main", view: sceneView, projection: sceneProjection }],
    windows: [{ id: "main", upscaling: { enabled: false, backend: "auto" } }],
  }),
  "render.set_upscaling": () => ({}),
  "render.add_window": () => null,
  "render.set_enabled": () => null,
  "render.pick": () => null,
  "render.bounds": () => null,
};

const sentTo = (h: ProjectEditor, appId: string, method: string) =>
  h.sent.filter((m) => m.appId === appId && m.method === method).map((m) => m.params);
/** What the Editor sends from `run` on, by method. */
async function during(h: ProjectEditor, run: () => Promise<unknown>) {
  const from = h.sent.length;
  await run();
  await h.frames(6);
  const sent = h.sent.slice(from);
  return (appId: string, method: string) =>
    sent.filter((m) => m.appId === appId && m.method === method).map((m) => m.params);
}
/** A Plugin with a Component of its own, as Game code that changed has. */
const withComponent = (id: string): Plugin =>
  definePlugin({
    name: "game.more",
    build: (app) => void app.add(ComponentKind, defineComponent(id, {})),
  });

/** Stands for the render package's Mesh Asset Kind. */
const meshKind = definePlugin({
  name: "icicle.meshStandIn",
  build: (app) =>
    void app
      .add(AssetKindKind, { id: "icicle.mesh", decode: (bytes: Uint8Array) => bytes })
      .add(ImporterKind, {
        id: "icicle.meshFile",
        version: 1,
        extensions: [".mesh"],
        produces: ["icicle.mesh"],
        settings: schema.object({}),
        defaults: {},
        import: async (ctx: ImportContext<unknown>) => ({ "": await ctx.read(ctx.path) }),
      }),
});

test("a rebuilt main's own Components can be added at once, and their cards show", async () => {
  const h = await projectEditor();
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(4);
  await h.rebuildMain([withComponent("game.Turret")]);
  await h.frames(6);
  await h.run("inspector.add-component", { component: "game.Turret" });
  await h.frames(6);
  expect(await h.find("button", "Turret")).toBeDefined();
});

test("the Inspector and the Hierarchy share one read of main's schema, again once it is rebuilt", async () => {
  const h = await projectEditor();
  await h.frames(4);
  const schemas = sentTo(h, "main", "registry.schema").length;
  expect(schemas).toBe(1);
  await h.rebuildMain();
  await h.frames(6);
  expect(sentTo(h, "main", "registry.schema")).toHaveLength(2);
});

test("a rebuilt main gets the Viewport's Windows, cameras, View Modes, grids and highlights again, and the cameras stay where they were", async () => {
  const h = await projectEditor({}, renderAnswers);
  await h.run("panel.focus.viewport");
  await h.frames(4);
  await h.run("viewport.cells", { count: 2 });
  await h.run("viewport.set-camera", { translation: [1, 2, 3], rotation: [0, 0, 0, 1] });
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(6);
  const again = await during(h, () => h.rebuildMain());
  expect(again("main", "render.add_window")).toMatchObject([{ window: "viewport-2" }]);
  expect(again("main", "render.set_window_size")).toMatchObject([{ window: "main" }]);
  expect(again("main", "render.set_view_override")).toMatchObject([
    { window: "main", override: { transform: { translation: [1, 2, 3] } } },
    { window: "viewport-2" },
  ]);
  expect(again("main", "render.set_view_mode").map((p) => p.window)).toEqual([
    "main",
    "viewport-2",
  ]);
  expect(again("main", "render.set_grid").map((p) => p.window)).toEqual(["main", "viewport-2"]);
  expect(again("main", "render.set_highlight").map((p) => p.layer)).toEqual([
    "hover",
    "selection",
    "active",
  ]);
  expect(again("main", "render.debug_draw").map((p) => p.windows)).toContainEqual(["main"]);
});

test("a rebuilt main gets the upscaling the user asked for again", async () => {
  const h = await projectEditor({}, renderAnswers);
  await h.run("viewport.upscaling", { enabled: true, backend: "wgsl-fsr", quality: "balanced" });
  const again = await during(h, () => h.rebuildMain());
  expect(again("main", "render.set_upscaling")).toEqual([
    { window: "main", enabled: true, backend: "wgsl-fsr", quality: "balanced" },
  ]);
});

test("a main rebuilt while playing has its Window stop drawing as the last one's had, until Stop", async () => {
  const h = await projectEditor({}, renderAnswers);
  await h.run("panel.focus.viewport");
  await h.frames(4);
  await h.run("play.toggle");
  await h.run("panel.focus.viewport");
  await h.frames(4);
  const again = await during(h, () => h.rebuildMain());
  expect(again("main", "render.set_enabled")).toEqual([{ window: "main", enabled: false }]);
  expect(again("play", "render.set_enabled")).toEqual([]);
  const stopped = await during(h, () => h.run("play.toggle"));
  expect(stopped("main", "render.set_enabled")).toEqual([{ window: "main", enabled: true }]);
});

test("Render Hiding reaches a rebuilt main by its Entities' new numbers, and each Play App", async () => {
  const h = await projectEditor();
  await h.run("entity.create-empty");
  await h.frames(4);
  await h.run("hierarchy.toggle-hidden", { entities: ["cube"] });
  await h.frames(4);
  const entity = async (appId: string) =>
    (await h.endpoint(appId).call("world.get_components", { entity: "cube", components: [] }))
      .entity;
  const again = await during(h, () => h.rebuildMain());
  expect(again("main", "render.set_hidden")).toEqual([{ entities: [await entity("main")] }]);

  for (let i = 0; i < 2; i++) {
    const played = await during(h, () => h.run("play.toggle"));
    expect(played("play", "render.set_hidden")).toEqual([{ entities: [await entity("play")] }]);
    await h.run("play.toggle");
  }
});

test("an Entity hidden by number is another App's after a rebuild, so it shows", async () => {
  const h = await projectEditor();
  const { results } = await h.main.call("world.apply", { ops: [{ op: "spawn", components: {} }] });
  await h.frames(4);
  await h.run("hierarchy.toggle-hidden", { entities: [`#${results[0]?.entity}`] });
  await h.frames(4);
  expect(sentTo(h, "main", "render.set_hidden").at(-1)).toEqual({ entities: [results[0]?.entity] });
  const again = await during(h, () => h.rebuildMain());
  expect(again("main", "render.set_hidden")).toEqual([{ entities: [] }]);
});

test("the Viewport's Software Rendering marker tells of the GPU a rebuilt main runs on", async () => {
  let fallback = false;
  const h = await projectEditor(
    {},
    {
      ...renderAnswers,
      "render.device_info": () => ({
        adapter: { vendor: "", architecture: "", device: "", description: "llvmpipe", fallback },
        backend: "vulkan",
        tier: "T1",
      }),
    },
  );
  await h.run("panel.focus.viewport");
  await h.frames(4);
  const marked = async () => (await h.nodes()).some((n) => n.name === "Software Rendering");
  expect(await marked()).toBe(false);
  fallback = true;
  await h.rebuildMain();
  await h.frames(20);
  expect(await marked()).toBe(true);
});

test("the Assets Panel's Thumbnails are drawn again by a rebuilt main", async () => {
  const h = await projectEditor(
    {},
    { ...renderAnswers, "render.thumbnail": () => ({}), "asset.load": () => ({}) },
    1600,
    { plugins: [meshKind], assets: { "ball.mesh": "ball" } },
  );
  await h.frames(20);
  expect(sentTo(h, "main", "render.thumbnail").map((p) => p.ref)).toEqual([
    "icicle.mesh:ball.mesh",
  ]);
  const again = await during(h, async () => {
    await h.rebuildMain();
    await h.frames(6);
  });
  expect(again("main", "render.thumbnail").map((p) => p.ref)).toEqual(["icicle.mesh:ball.mesh"]);
});

test("an Entity selected by number is another App's after a rebuild, so it is deselected; one with a Scene Id stays", async () => {
  const h = await projectEditor();
  const { results } = await h.main.call("world.apply", { ops: [{ op: "spawn", components: {} }] });
  await h.frames(4);
  await h.run("selection.set", { entities: [`#${results[0]?.entity}`, "cube"] });
  await h.rebuildMain();
  await h.frames(4);
  expect((await h.state()).selection).toEqual({ entities: ["cube"], active: "cube" });
});

test("a drag under way when main is rebuilt is cancelled, and an edit after it is undone on its own", async () => {
  const h = await projectEditor();
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(6);
  const { rect } = await h.find("slider", "Position X");
  const [x, y] = [rect.x + rect.width / 2, rect.y + rect.height / 2];
  const input = async (...events: JsonObject[]) => {
    await h.agent.call("editor.input", { events: events as never });
    await h.frames(4);
  };
  const position = async () => {
    const { components } = await h.main.call("world.get_components", { entity: "cube" });
    return (components["icicle.Transform"] as { translation: number[] }).translation[0];
  };
  await input({ kind: "pointer", phase: "down", x, y });
  await input({ kind: "pointer", phase: "move", x: x + 10, y, buttons: 1 });
  await input({ kind: "pointer", phase: "move", x: x + 60, y, dx: 50, dy: 0, buttons: 1 });
  expect(await position()).not.toBe(0);
  await h.rebuildMain();
  await h.frames(6);
  expect(await position()).toBe(0);
  await input({ kind: "pointer", phase: "up", x: x + 60, y });
  expect((await h.state()).undo.depth).toBe(0);
  await h.run("entity.create-empty");
  expect((await h.state()).undo.depth).toBe(1);
});

test("main's Undo Groups outlive a rebuild, which carries its World over", async () => {
  const h = await projectEditor();
  await h.run("entity.create-empty");
  await h.frames(2);
  await h.rebuildMain();
  await h.frames(4);
  expect((await h.state()).scene?.dirty).toBe(true);
  await h.run("edit.undo");
  expect(await h.sceneIds()).toEqual(["cube"]);
});

test("the Assets Panel lists a rebuilt main's files and reads its Asset Kinds again", async () => {
  const h = await projectEditor();
  await h.frames(20);
  const again = await during(h, async () => {
    await h.rebuildMain();
    await h.frames(20);
  });
  expect(again("main", "asset.kinds")).toHaveLength(1);
  expect(again("main", "asset.list")).toHaveLength(1);
  expect(again("main", "asset.file_changes")[0]).toEqual({});
});

/** Stands for the render package's VFX Asset Kind. */
const vfxKind = definePlugin({
  name: "icicle.vfxStandIn",
  build: (app) =>
    void app.add(AssetKindKind, {
      id: "icicle.vfx",
      extensions: [".vfx.toml"],
      decode: (bytes: Uint8Array) => parseToml(new TextDecoder().decode(bytes)),
      describe: (doc: unknown) => doc as JsonValue,
      author: (json: JsonValue) => new TextEncoder().encode(tomlText(json as JsonObject)),
    }),
});

test("the VFX Graph's open asset is loaded in a rebuilt main, which did not load it yet", async () => {
  const h = await projectEditor({}, {}, 1600, {
    plugins: [vfxKind],
    assets: { "vfx/fountain.vfx.toml": 'format = "icicle.vfx@1"\n[emitters.jet]\ncapacity = 8\n' },
  });
  await h.run("vfx.open", { path: "vfx/fountain.vfx.toml" });
  await h.frames(6);
  const again = await during(h, () => h.rebuildMain());
  expect(again("main", "asset.load")).toEqual([{ ref: "icicle.vfx:vfx/fountain.vfx.toml" }]);
});
