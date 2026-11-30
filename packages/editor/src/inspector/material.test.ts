import {
  type App,
  AssetKindKind,
  AssetSourceKind,
  asset,
  createApp,
  createInspectionClient,
  defineComponent,
  definePlugin,
  InspectionPlugin,
  type JsonObject,
  type JsonValue,
  memoryAssetSource,
  parseToml,
  type Send,
  serveInspection,
  TransformPlugin,
  tomlText,
} from "@icicle-engine/core";
import { UiRuntime, type UiTree } from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import { editorPlugin } from "../editor-plugin.ts";
import { projectEditor } from "../project-editor.fixture.ts";
import type { EditorUiNode } from "../protocol.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

const unit = { type: "number", minimum: 0, maximum: 1 };
const object = (properties: JsonObject): JsonObject => ({
  type: "object",
  properties,
  additionalProperties: false,
});
/** Material JSON Schemas as `render.shading_models` gives them, cut down to a few params; the hero is a file of PBR version 1. */
const shadingModels = {
  default: "icicle.pbr@2",
  models: [
    {
      id: "icicle.pbr@2",
      schema: object({
        shadingModel: { const: "icicle.pbr@2" },
        params: object({
          baseColorFactor: {
            type: "array",
            items: { type: "number" },
            minItems: 4,
            maxItems: 4,
            default: [1, 1, 1, 1],
            "x-icicle": { color: { space: "linear", premultiplied: false } },
          },
          metallicFactor: { ...unit, default: 1 },
          roughnessFactor: { ...unit, default: 1 },
        }),
        renderState: object({
          alphaMode: { enum: ["opaque", "mask"], default: "opaque" },
          doubleSided: { type: "boolean", default: false },
        }),
        switches: object({}),
      }),
    },
    {
      id: "icicle.unlit@2",
      schema: object({
        shadingModel: { const: "icicle.unlit@2" },
        params: object({
          baseColorFactor: {
            type: "array",
            items: { type: "number" },
            minItems: 4,
            maxItems: 4,
            default: [1, 1, 1, 1],
            "x-icicle": { color: { space: "linear", premultiplied: false } },
          },
        }),
        renderState: object({ alphaMode: { enum: ["opaque"], default: "opaque" } }),
        switches: object({}),
      }),
    },
  ],
};

// Stand-ins for the render package's Material Asset Kind and MeshRenderer.
const MaterialKind = {
  id: "icicle.material",
  extensions: [".material.toml"],
  author: (json: JsonValue) => new TextEncoder().encode(tomlText(json as JsonObject)),
  decode: (bytes: Uint8Array) => parseToml(new TextDecoder().decode(bytes)),
};
const MeshRenderer = defineComponent("icicle.MeshRenderer", {
  mesh: asset("icicle.mesh"),
  material: asset("icicle.material"),
});
const HERO =
  'shadingModel = "icicle.pbr@1"\n\n[params]\nmetallicFactor = 0\nroughnessFactor = 0.5\n';

const MATERIAL_FILES = {
  "materials/hero.material.toml": HERO,
  "materials/plain.material.toml": 'id = "pane1aaaaa"\nshadingModel = "icicle.unlit@2"\n',
};
/** The Asset Kinds and Component a Render Plugin would add; `files` adds the Materials too. */
const materialStandIn = (files = true) =>
  definePlugin({
    name: "icicle.materialStandIn",
    register: [MeshRenderer],
    build(app) {
      app.add(AssetKindKind, { id: "icicle.mesh", decode: (bytes: Uint8Array) => bytes });
      app.add(AssetKindKind, MaterialKind);
      if (files) app.add(AssetSourceKind, memoryAssetSource("icicle.testFiles", MATERIAL_FILES));
    },
  });
// A 1 x 1 grey PNG, unfiltered.
const GREY =
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNoaGj4DwAFhAKAjM1mJgAAAABJRU5ErkJggg==";
/** What a Render Plugin answers the Inspector's `render.*` calls with. */
const renderAnswers: Readonly<Record<string, (params: JsonObject) => JsonValue>> = {
  "render.shading_models": () => shadingModels,
  "render.thumbnail": ({ ref }) => ({
    ref: ref as string,
    generation: 1,
    width: 1,
    height: 1,
    pixelHash: "grey",
    preview: { width: 1, height: 1, base64: GREY },
  }),
};

const flat = (list: readonly EditorUiNode[]): EditorUiNode[] =>
  list.flatMap((n) => [n, ...flat(n.children ?? [])]);

/**
 * An Editor App in a 1600 x 900 window editing a `main` whose assets hold the Materials
 * `materials/hero.material.toml` and `materials/plain.material.toml`, with the Entity `crate` drawn with
 * the hero; `render.*` answers stand in for a Render Plugin.
 */
async function editing() {
  const start = async () => {
    const app = createApp({
      plugins: [InspectionPlugin, TransformPlugin, materialStandIn()],
      mode: "edit",
    });
    apps.push(app);
    await app.start();
    return app;
  };
  let main = await start();
  const toMain: Send = (message, signal) => serveInspection(main)(message, signal);
  const mainClient = createInspectionClient(toMain);
  await mainClient.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "crate",
        components: {
          "icicle.Transform": {},
          "icicle.MeshRenderer": { material: "icicle.material:materials/hero.material.toml" },
        },
      },
    ],
  });
  /** Every call the Editor made to main, oldest first. */
  const sent: { method: string; params: JsonObject }[] = [];
  const answers = renderAnswers;
  const editor = createApp({
    plugins: [
      InspectionPlugin,
      editorPlugin({
        connect: () => async (message, signal) => {
          const { id, method, params = {} } = JSON.parse(message);
          sent.push({ method, params });
          const answer = answers[method];
          if (!answer) return toMain(message, signal);
          return JSON.stringify({ jsonrpc: "2.0", id, result: answer(params) });
        },
      }),
    ],
  });
  apps.push(editor);
  await editor.start();
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  /** Frames enough for the Inspector's reads and writes to land, `dt` seconds apart. */
  const settle = async (dt = 1 / 60, n = 6) => {
    for (let i = 0; i < n; i++) {
      editor.step(dt);
      main.step(1 / 60);
      tree.layout(runtime.atlas.engine);
      await new Promise((resolve) => setTimeout(resolve, 0));
    }
  };
  await settle();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const find = async (role: string, name: string) => {
    const found = (await nodes()).find((n) => n.role === role && n.name === name);
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    return found;
  };
  const names = async () => (await nodes()).map((n) => n.name);
  const inside = async (node: EditorUiNode) =>
    flat(node.children ?? []).flatMap((n) => (n.name === undefined ? [] : [n.name]));
  const input = async (...events: readonly object[]) => {
    await agent.call("editor.input", { events: events as never });
    await settle();
  };
  const at = ({ rect }: EditorUiNode) => [rect.x + rect.width / 2, rect.y + rect.height / 2];
  const click = async (node: EditorUiNode) => {
    const [x, y] = at(node);
    await input({ kind: "pointer", phase: "down", x, y }, { kind: "pointer", phase: "up", x, y });
  };
  const type = async (field: string, text: string) => {
    await click(await find("slider", field));
    await input({ kind: "text", text });
    await input({ kind: "key", key: "Enter" });
  };
  const run = async (id: string, args?: JsonValue) => {
    const r = await agent.call("editor.run_command", { id, ...(args !== undefined && { args }) });
    await settle();
    return r;
  };
  const file = async (path = "materials/hero.material.toml") =>
    (await mainClient.call("asset.read", { path })).json as JsonObject;
  const state = () => agent.call("editor.state");
  const paste = () => runtime.windowSurface("main")?.paste();
  return {
    paste,
    get main() {
      return main;
    },
    /** Puts an App with the files as they were at first in main's place. */
    async replaceMain() {
      main = await start();
      await settle();
    },
    mainClient,
    sent,
    settle,
    nodes,
    names,
    find,
    inside,
    input,
    click,
    type,
    run,
    file,
    state,
  };
}

test("a Material selected in the Assets shows in the Inspector: its file, Shading Model and params by its schema", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/plain.material.toml"] });
  expect(await s.names()).toContain("Material · materials");
  // Its Asset Id, beside the button that copies it.
  expect(await s.names()).toContain("pane1aaaaa");
  await s.click(await s.find("button", "Copy Asset ID"));
  expect((await s.state()).status).toBe("Copied asset ID");
  expect(await s.paste()).toBe("pane1aaaaa");
  await s.run("assets.select", { paths: ["materials/hero.material.toml"] });
  expect((await s.state()).assetSelection).toEqual(["materials/hero.material.toml"]);
  expect(await s.names()).toEqual(
    expect.arrayContaining([
      "hero, Material",
      "Shading Model",
      "Base Color Factor",
      "Metallic Factor",
      "Roughness Factor",
      "Render State",
    ]),
  );
  expect(await s.inside(await s.find("slider", "Roughness Factor"))).toContain("0.5");
  expect(await s.inside(await s.find("button", "Shading Model"))).toContain("icicle.pbr");
  expect(await s.names()).not.toContain("Add Component");
});

const HERO_REF = "icicle.material:materials/hero.material.toml";

test("a typed param writes the Material file, its shortest 32-bit decimal, which the running App applies at once, as one Undo Group that undo writes back", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/hero.material.toml"] });
  const before = (await s.mainClient.call("asset.info", { ref: HERO_REF })).generation;
  await s.type("Roughness Factor", "0.53");
  expect((await s.file()).params).toEqual({ metallicFactor: 0, roughnessFactor: 0.53 });
  const info = await s.mainClient.call("asset.info", { ref: HERO_REF });
  expect(info.generation).toBeGreaterThan(before);
  expect((await s.state()).undo).toMatchObject({ undoLabel: "Change Roughness Factor", depth: 1 });
  expect(await s.names()).toContain("Saved");

  await s.run("edit.undo");
  expect((await s.file()).params).toEqual({ metallicFactor: 0, roughnessFactor: 0.5 });
  expect(await s.inside(await s.find("slider", "Roughness Factor"))).toContain("0.5");
  // Undoing a file write leaves the Inspector on the Material.
  expect(await s.names()).toContain("hero, Material");
  await s.run("edit.redo");
  expect((await s.file()).params).toEqual({ metallicFactor: 0, roughnessFactor: 0.53 });
});

test("undoing a param another client changed since fails with a Toast that offers Force Undo, which writes it back", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/hero.material.toml"] });
  await s.type("Roughness Factor", "0.25");
  await s.mainClient.call("asset.write", {
    path: "materials/hero.material.toml",
    json: { shadingModel: "icicle.pbr@1", params: { roughnessFactor: 0.9 } },
  });
  await expect(s.run("edit.undo")).rejects.toThrow("changed since this edit");
  await s.settle();
  expect((await s.state()).toasts.at(-1)?.actions).toContain("edit.force-undo");
  expect((await s.file()).params).toEqual({ roughnessFactor: 0.9 });
  await s.run("edit.force-undo");
  expect((await s.file()).params).toEqual({ metallicFactor: 0, roughnessFactor: 0.5 });
});

test("a drag previews the Material in the running App without writing its file, then writes it once as one Undo Group", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/hero.material.toml"] });
  const field = await s.find("slider", "Roughness Factor");
  const [x, y] = [field.rect.x + field.rect.width / 2, field.rect.y + field.rect.height / 2];
  await s.input({ kind: "pointer", phase: "down", x, y });
  await s.input({ kind: "pointer", phase: "move", x: x + 3, y, buttons: 1 });
  await s.input({ kind: "pointer", phase: "move", x: x + 3, y, dx: 10, dy: 0, buttons: 1 });
  expect((await s.file()).params).toEqual({ metallicFactor: 0, roughnessFactor: 0.5 });
  expect((await s.mainClient.call("asset.info", { ref: HERO_REF })).previewed).toBe(true);
  expect(await s.names()).toContain("Previewing");
  expect(s.sent.some((m) => m.method === "asset.preview")).toBe(true);
  expect(s.sent.some((m) => m.method === "asset.write")).toBe(false);

  await s.input({ kind: "pointer", phase: "up", x: x + 3, y });
  const roughness = (await s.file()).params as { roughnessFactor: number };
  expect(roughness.roughnessFactor).toBeGreaterThan(0.5);
  expect(s.sent.filter((m) => m.method === "asset.write")).toHaveLength(1);
  expect((await s.state()).undo.depth).toBe(1);
  expect(await s.names()).toContain("Saved");
  await s.run("edit.undo");
  expect((await s.file()).params).toEqual({ metallicFactor: 0, roughnessFactor: 0.5 });
});

test("another Shading Model rewrites the Material for it, keeping the params both have, as one Undo Group", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/hero.material.toml"] });
  await s.click(await s.find("button", "Shading Model"));
  await s.click(await s.find("menuitem", "icicle.unlit"));
  expect(await s.file()).toEqual({ shadingModel: "icicle.unlit@2" });
  expect(await s.names()).not.toContain("Roughness Factor");
  expect((await s.state()).undo.undoLabel).toBe("Change Shading Model");
  await s.run("edit.undo");
  expect(await s.file()).toEqual({
    shadingModel: "icicle.pbr@1",
    params: { metallicFactor: 0, roughnessFactor: 0.5 },
  });
  expect(await s.names()).toContain("Roughness Factor");
});

test("the preview is the Material's Thumbnail, drawn again once edits pause", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/hero.material.toml"] });
  const drawn = () => s.sent.filter((m) => m.method === "render.thumbnail");
  expect(drawn().map((m) => m.params)).toEqual([
    { ref: HERO_REF, size: 256, inline: "preview", file: false },
  ]);
  expect((await s.find("image", "Preview")).rect.width).toBe(128);

  await s.click(await s.find("slider", "Metallic Factor"));
  await s.input({ kind: "key", key: "Enter" });
  for (let i = 0; i < 3; i++) await s.input({ kind: "key", key: "ArrowUp" });
  expect(drawn()).toHaveLength(1);
  await s.settle(0.2);
  expect(drawn()).toHaveLength(2);
});

test("an Entity drawn with a Material file shows the Material as a card under its Components", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/plain.material.toml"] });
  await s.run("selection.set", { entities: ["crate"] });
  expect(await s.names()).toEqual(
    expect.arrayContaining(["Transform", "Mesh Renderer", "hero, Material", "Roughness Factor"]),
  );
  await s.type("Roughness Factor", "0.75");
  expect((await s.file()).params).toEqual({ metallicFactor: 0, roughnessFactor: 0.75 });

  // The Inspector follows the Assets again once they change after the Selection.
  await s.run("assets.select", { paths: ["materials/plain.material.toml"] });
  expect(await s.names()).toContain("plain, Material");
  expect(await s.names()).not.toContain("Transform");
});

test("a change another client writes to the Material file shows in the Inspector", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/hero.material.toml"] });
  await s.mainClient.call("asset.write", {
    path: "materials/hero.material.toml",
    json: { shadingModel: "icicle.pbr@1", params: { roughnessFactor: 0.125 } },
  });
  await s.settle(0.3, 2);
  await s.settle();
  expect(await s.inside(await s.find("slider", "Roughness Factor"))).toContain("0.125");
  // A param the file leaves out shows its default.
  expect(await s.inside(await s.find("slider", "Metallic Factor"))).toContain("1.0");
});

test("an Asset that is no Material shows its file and that there is nothing to edit; an opened Material shows in the focused Inspector", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["models/crate.glb"] });
  expect(await s.names()).toEqual(
    expect.arrayContaining(["crate, File", "Nothing to edit in this kind of asset"]),
  );
  // Opening a Material, as a double click in the Assets does, shows it in the Inspector.
  await s.run("assets.open", { path: "materials/hero.material.toml" });
  expect(await s.names()).toContain("Roughness Factor");
  expect((await s.state()).focus.panel).toBe("inspector");
});

test("Esc during a drag drops the preview: the running App reads the unchanged file again and nothing goes on the stack", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/hero.material.toml"] });
  const field = await s.find("slider", "Roughness Factor");
  const [x, y] = [field.rect.x + field.rect.width / 2, field.rect.y + field.rect.height / 2];
  await s.input({ kind: "pointer", phase: "down", x, y });
  await s.input({ kind: "pointer", phase: "move", x: x + 3, y, buttons: 1 });
  await s.input({ kind: "pointer", phase: "move", x: x + 3, y, dx: 10, dy: 0, buttons: 1 });
  await s.input({ kind: "key", key: "Escape" });
  await s.input({ kind: "pointer", phase: "up", x: x + 3, y });
  expect((await s.mainClient.call("asset.info", { ref: HERO_REF })).previewed).toBeFalsy();
  expect(s.sent.some((m) => m.method === "asset.write")).toBe(false);
  expect((await s.state()).undo.depth).toBe(0);
  expect(await s.inside(await s.find("slider", "Roughness Factor"))).toContain("0.5");
});

test("while playing a Material edit writes main's file, never the Play App's, onto main's Undo, which undo writes back after Stop", async () => {
  const h = await projectEditor({}, renderAnswers, 1600, {
    plugins: [materialStandIn(false)],
    assets: MATERIAL_FILES,
  });
  const settle = async () => {
    for (let i = 0; i < 6; i++) {
      await h.app.assets.settled();
      h.app.step(1 / 60);
      await h.frames(1);
    }
  };
  const roughness = async (client: typeof h.main) =>
    ((await client.call("asset.read", { path: "materials/hero.material.toml" })).json as JsonObject)
      .params;
  await h.run("play.toggle");
  await h.run("assets.select", { paths: ["materials/hero.material.toml"] });
  await settle();
  await h.click(await h.find("slider", "Roughness Factor"));
  await h.agent.call("editor.input", {
    events: [
      { kind: "text", text: "0.25" },
      { kind: "key", key: "Enter" },
    ] as never,
  });
  await settle();
  expect(h.sent.filter((m) => m.appId === "play" && m.method.startsWith("asset."))).toEqual([]);
  expect(await roughness(h.main)).toEqual({ metallicFactor: 0, roughnessFactor: 0.25 });
  expect(await roughness(h.endpoint("play"))).toEqual({ metallicFactor: 0, roughnessFactor: 0.5 });

  await h.run("play.toggle");
  expect((await h.state()).undo.undoLabel).toBe("Change Roughness Factor");
  await h.run("edit.undo");
  expect(await roughness(h.main)).toEqual({ metallicFactor: 0, roughnessFactor: 0.5 });
});

test("Play started during a drag of a Material param drops the preview, and leaves the file and main's Undo as they were", async () => {
  const h = await projectEditor({}, renderAnswers, 1600, {
    plugins: [materialStandIn(false)],
    assets: MATERIAL_FILES,
  });
  const settle = async () => {
    for (let i = 0; i < 6; i++) {
      await h.app.assets.settled();
      h.app.step(1 / 60);
      await h.frames(1);
    }
  };
  const input = async (event: object) => {
    await h.agent.call("editor.input", { events: [event] as never });
    await settle();
  };
  await h.run("assets.select", { paths: ["materials/hero.material.toml"] });
  await settle();
  const { rect } = await h.find("slider", "Roughness Factor");
  const [x, y] = [rect.x + rect.width / 2, rect.y + rect.height / 2];
  await input({ kind: "pointer", phase: "down", x, y });
  await input({ kind: "pointer", phase: "move", x: x + 3, y, buttons: 1 });
  await input({ kind: "pointer", phase: "move", x: x + 3, y, dx: 10, dy: 0, buttons: 1 });
  const previewed = async () => (await h.main.call("asset.info", { ref: HERO_REF })).previewed;
  expect(await previewed()).toBe(true);
  await h.run("play.toggle");
  await settle();
  expect(await previewed()).toBeFalsy();
  await input({ kind: "pointer", phase: "move", x: x + 3, y, dx: 10, dy: 0, buttons: 1 });
  await input({ kind: "pointer", phase: "up", x: x + 3, y });
  expect(await previewed()).toBeFalsy();
  await h.run("play.toggle");
  expect(h.sent.some((m) => m.method === "asset.write")).toBe(false);
  expect((await h.state()).undo.depth).toBe(0);
  await h.run("entity.create-empty");
  expect((await h.state()).undo.depth).toBe(1);
});

test("an App that takes main's place gives its Shading Models anew, and a change of its file shows", async () => {
  const s = await editing();
  await s.run("assets.select", { paths: ["materials/hero.material.toml"] });
  // The Editor's own writes take the first App's count of generations ahead of the next one's.
  for (const roughness of ["0.1", "0.2", "0.3"]) await s.type("Roughness Factor", roughness);
  const models = () => s.sent.filter((m) => m.method === "render.shading_models").length;
  expect(models()).toBe(1);
  await s.replaceMain();
  expect(models()).toBe(2);
  expect(await s.inside(await s.find("slider", "Roughness Factor"))).toContain("0.5");
  const json = await s.file();
  await s.mainClient.call("asset.write", {
    path: "materials/hero.material.toml",
    json: { ...json, params: { ...(json.params as JsonObject), roughnessFactor: 0.75 } },
  });
  await s.settle(0.3, 4);
  expect(await s.inside(await s.find("slider", "Roughness Factor"))).toContain("0.75");
});
