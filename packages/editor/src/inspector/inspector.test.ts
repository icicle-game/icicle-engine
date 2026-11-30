import {
  type App,
  AssetKindKind,
  asset,
  createApp,
  createInspectionClient,
  defineComponent,
  definePlugin,
  defineResource,
  enumOf,
  f32,
  InspectionPlugin,
  type JsonValue,
  type Optional,
  serveInspection,
  TransformPlugin,
  vec3f,
} from "@icicle-engine/core";
import { type UiNode, UiRuntime, type UiTree } from "@icicle-engine/ui";
import { encode } from "fast-png";
import { afterEach, expect, test } from "vitest";
import { editorPlugin } from "../editor-plugin.ts";
import type { UserPreferenceStore } from "../preferences.ts";
import { projectEditor } from "../project-editor.fixture.ts";
import type { EditorUiNode } from "../protocol.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

const Spin = defineComponent("game.Spin", {
  speed: f32.default(0.65),
  axis: vec3f.default([0, 1, 0]),
  mesh: asset("game.mesh"),
});
const Tag = defineComponent("game.Marker", { mode: enumOf("loop", "once") });
const Prop = defineComponent("game.Prop", { model: asset("icicle.mesh") });
const Visibility = defineComponent("icicle.Visibility", { mode: enumOf("inherited", "hidden") });
const Weather = defineResource("game.Weather", { wind: f32.unit("m/s") });
const GamePlugin = definePlugin({
  name: "game",
  register: [Spin, Tag, Prop, Weather],
  build(app) {
    app.add(AssetKindKind, { id: "game.mesh", decode: (bytes: Uint8Array) => bytes });
  },
});
// Stands for the render package: Visibility, which the header's eye toggles, and meshes.
const VisibilityPlugin = definePlugin({
  name: "icicle.visibilityStandIn",
  register: [Visibility],
  build(app) {
    app.add(AssetKindKind, { id: "icicle.mesh", decode: (bytes: Uint8Array) => bytes });
  },
});

const flat = (list: readonly EditorUiNode[]): EditorUiNode[] =>
  list.flatMap((n) => [n, ...flat(n.children ?? [])]);

const THUMBNAIL = btoa(
  String.fromCharCode(...encode({ width: 1, height: 1, data: new Uint8Array([9, 8, 7, 255]) })),
);

/** Assets the picker lists and their Thumbnails, answered in place of main's methods. */
const assetAnswers: Readonly<Record<string, (params: { path: string }) => JsonValue>> = {
  "asset.load": () => ({}),
  "render.thumbnail": () => ({ pixelHash: "cafe", preview: { base64: THUMBNAIL } }),
  "asset.list": () => ({
    files: [
      { path: "models/cube.glb" },
      { path: "models/ball.glb" },
      { path: "models/cone.glb", id: "cane1aaaaa" },
      { path: "readme.txt" },
    ],
  }),
  "asset.resolve": (params) => {
    const { ref } = params as unknown as { ref: string };
    const path = (ref.split(":").at(-1) ?? "").replace("cane1aaaaa", "models/cone.glb");
    return { path, ...(ref.includes(":") && { kind: ref.split(":")[0] as string, ref }) };
  },
  "asset.kinds": () => ({ kinds: [{ id: "game.mesh", extensions: [] }] }),
  "asset.importers": () => ({
    importers: [{ produces: ["game.mesh"], extensions: [".glb"] }],
  }),
  "asset.file": ({ path }) => ({
    path,
    assets: [
      {
        ref: `game.mesh:${path}#mesh/${path.includes("cube") ? "Cube" : "Ball"}`,
        kind: "game.mesh",
      },
    ],
  }),
};

/** An Editor App in a 1600 x 900 window editing a `main` with a cube and a ball that spin. */
async function inspecting(
  preferences?: Optional<UserPreferenceStore>,
  answers: Readonly<Record<string, (params: { path: string }) => JsonValue>> = {},
) {
  const main = createApp({
    plugins: [InspectionPlugin, TransformPlugin, GamePlugin, VisibilityPlugin],
    mode: "edit",
  });
  apps.push(main);
  await main.start();
  main.world.insertResource(Weather, { wind: 3 });
  const toMain = serveInspection(main);
  const mainClient = createInspectionClient(toMain);
  await mainClient.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "cube",
        components: { "icicle.Transform": {}, "game.Spin": {}, "game.Marker": {} },
      },
      {
        op: "spawn",
        sceneId: "ball",
        components: { "icicle.Transform": {}, "game.Spin": { speed: 2 } },
      },
    ],
  });
  const editor = createApp({
    plugins: [
      InspectionPlugin,
      editorPlugin({
        preferences,
        connect: () => async (message, signal) => {
          const { id, method, params = {} } = JSON.parse(message);
          const answer = answers[method] ?? assetAnswers[method];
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
  /** Frames enough for the Inspector's reads and writes to land. */
  const settle = async (dt = 1 / 60) => {
    for (let i = 0; i < 6; i++) {
      editor.step(i === 0 ? dt : 1 / 60);
      tree.layout(runtime.atlas.engine);
      await new Promise((resolve) => setTimeout(resolve, 0));
    }
  };
  await settle();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const find = async (role: string, name: string) => {
    // The Asset Browser's type chips have names of fields.
    const found = (await nodes()).find(
      (n) => n.role === role && n.name === name && !n.id.includes("/assets-toolbar/"),
    );
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    return found;
  };
  /** The button of the asset field `label`. */
  const field = async (label: string) => {
    const found = (await nodes()).find((n) => n.name?.startsWith(`${label}: `));
    if (!found) throw new Error(`No asset field "${label}" in the Inspector.`);
    return found;
  };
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
  const key = (k: string) => input({ kind: "key", key: k });
  const type = (text: string) => input({ kind: "text", text });
  const run = async (id: string, args?: JsonValue) => {
    const r = await agent.call("editor.run_command", { id, ...(args !== undefined && { args }) });
    await settle();
    return r;
  };
  const select = (...entities: string[]) => run("selection.set", { entities });
  const component = async (entity: string, id: string) =>
    (await mainClient.call("world.get_components", { entity })).components[id] as Optional<
      Record<string, JsonValue>
    >;
  const state = () => agent.call("editor.state");
  /** The node a drag is over that takes it. */
  const dragTarget = () => runtime.windowSurface("main")?.state.drag?.targetId;
  return {
    at,
    dragTarget,
    tree,
    editor,
    main,
    agent,
    mainClient,
    settle,
    nodes,
    find,
    field,
    inside,
    input,
    click,
    key,
    type,
    run,
    select,
    component,
    state,
  };
}

test("the Inspector shows the selected Entity's Components as cards of fields named from their schema", async () => {
  const s = await inspecting();
  await s.select("cube");
  for (const card of ["Transform", "Spin", "Marker"]) {
    expect((await s.find("button", card)).states).toContain("expanded");
  }
  const names = (await s.nodes()).map((n) => n.name);
  expect(names).toEqual(
    expect.arrayContaining([
      "Position X",
      "Rotation Z",
      "Scale Y",
      "Speed",
      "Axis X",
      "Mesh: None, Mesh",
      "Mode",
      "Add Component",
    ]),
  );
  // In the 320 wide Inspector, X, Y and Z line up across the rows, each at least 56 wide.
  for (const axis of ["X", "Y", "Z"]) {
    const rects = await Promise.all(
      ["Position", "Rotation", "Scale"].map(
        async (row) => (await s.find("slider", `${row} ${axis}`)).rect,
      ),
    );
    expect(new Set(rects.map((r) => r.x)).size).toBe(1);
    expect(rects.every((r) => r.width >= 56)).toBe(true);
  }
  // The Entity's name is its Scene Id; its Scene Id and visibility are not cards.
  expect((await s.find("textbox", "Name")).role).toBe("textbox");
  expect(names).not.toContain("Scene Id");
  expect(names).not.toContain("Visibility");
});

test("a typed value writes main as one Undo Group named after the field, and undo puts it back", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.click(await s.find("slider", "Speed"));
  await s.type("2.5");
  await s.key("Enter");
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(2.5);
  expect((await s.state()).undo).toMatchObject({ undoLabel: "Change Speed", depth: 1 });

  await s.run("edit.undo");
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(0.65);
  expect(await s.inside(await s.find("slider", "Speed"))).toContain("0.65");
});

test("Up steps within 500 ms of each other on one field are one Undo Group; a later step starts another", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.click(await s.find("slider", "Speed"));
  await s.key("Enter");
  for (let i = 0; i < 3; i++) await s.key("ArrowUp");
  const speed = (await s.component("cube", "game.Spin"))?.speed as number;
  expect(speed).toBeGreaterThan(0.65);
  expect((await s.state()).undo.depth).toBe(1);

  await s.settle(0.6);
  await s.key("ArrowUp");
  expect((await s.state()).undo.depth).toBe(2);
  await s.run("edit.undo");
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(speed);
  await s.run("edit.undo");
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(0.65);
});

test("leaving a field with text that cannot be read puts the value back with a status receipt", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.click(await s.find("slider", "Position X"));
  await s.type("1 +");
  await s.click(await s.find("button", "Transform"));
  expect((await s.state()).status).toBe("Reverted Position X");
  expect((await s.component("cube", "icicle.Transform"))?.translation).toEqual([0, 0, 0]);
});

test("the rotation quaternion shows as Euler degrees and a typed angle writes the quaternion", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.click(await s.find("slider", "Rotation Y"));
  await s.type("90");
  await s.key("Enter");
  const rotation = (await s.component("cube", "icicle.Transform"))?.rotation as number[];
  expect(rotation.map((v) => Math.round(v * 1e4) / 1e4 + 0)).toEqual([
    0,
    Math.round(Math.SQRT1_2 * 1e4) / 1e4,
    0,
    Math.round(Math.SQRT1_2 * 1e4) / 1e4,
  ]);
  expect(await s.inside(await s.find("slider", "Rotation Y"))).toContain("90.0");
});

test("with several Entities selected, a value they differ in shows mixed and a typed value goes to all", async () => {
  const s = await inspecting();
  await s.select("cube", "ball");
  expect(await s.inside(await s.find("slider", "Speed"))).toContain("—");
  // Marker is only on the cube, so only the Components both have show.
  expect((await s.nodes()).some((n) => n.name === "Marker")).toBe(false);
  expect(await s.find("button", "Spin")).toBeDefined();

  await s.click(await s.find("slider", "Speed"));
  await s.type("4");
  await s.key("Enter");
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(4);
  expect((await s.component("ball", "game.Spin"))?.speed).toBe(4);
  expect((await s.state()).undo.depth).toBe(1);
});

test("a change main makes elsewhere shows in the Inspector", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.mainClient.call("world.apply", {
    ops: [{ op: "mutate", entity: "cube", components: { "game.Spin": { speed: 7 } } }],
  });
  await s.settle();
  expect(await s.inside(await s.find("slider", "Speed"))).toContain("7.0");
});

test("with nothing selected the Inspector shows the Scene's Resources", async () => {
  const s = await inspecting();
  const names = (await s.nodes()).map((n) => n.name);
  expect(names).toEqual(
    expect.arrayContaining(["Scene", "No selection — showing scene settings", "Weather", "Wind"]),
  );
  // The App's own clock and random state are not Scene settings.
  expect(names).not.toContain("Time");
  expect(names).not.toContain("Rng");
  expect(names).not.toContain("Add Component");
  await s.click(await s.find("slider", "Wind"));
  await s.type("5");
  await s.key("Enter");
  const { resources } = await s.mainClient.call("world.get_resources", {
    resources: ["game.Weather"],
  });
  expect(resources["game.Weather"]).toEqual({ wind: 5 });
  await s.run("edit.undo");
  expect(
    (await s.mainClient.call("world.get_resources", { resources: ["game.Weather"] })).resources,
  ).toEqual({ "game.Weather": { wind: 3 } });
});

test("components are added from the registry, reset, and removed, each one Undo Group", async () => {
  const s = await inspecting();
  await s.select("ball");
  expect(await s.run("inspector.add-component", { component: "game.Marker" })).toEqual({});
  expect(await s.component("ball", "game.Marker")).toEqual({ mode: "loop" });
  expect(await s.find("button", "Marker")).toBeDefined();

  await s.run("inspector.reset-component", { component: "game.Spin" });
  expect((await s.component("ball", "game.Spin"))?.speed).toBe(0.65);

  await s.run("inspector.remove-component", { component: "game.Spin" });
  expect(await s.component("ball", "game.Spin")).toBeUndefined();
  expect((await s.nodes()).some((n) => n.name === "Spin")).toBe(false);

  expect((await s.state()).undo.depth).toBe(3);
  await s.run("edit.undo");
  expect((await s.component("ball", "game.Spin"))?.speed).toBe(0.65);
});

test("Add Component asks for the component with a Quick Pick of those the Entity lacks", async () => {
  const s = await inspecting();
  await s.select("ball");
  await s.click(await s.find("button", "Add Component"));
  expect((await s.state()).focus.popup).toBe("quick-pick");
  const names = (await s.nodes()).map((n) => n.name);
  expect(names).toContain("Marker");
  expect(names).not.toContain("Scene Id");
});

test("a component's values copy and paste onto another Entity as one Undo Group", async () => {
  const s = await inspecting();
  await s.select("ball");
  const { result } = await s.run("inspector.copy-component", { component: "game.Spin" });
  expect((result as { text: string }).text).toContain("speed = 2");
  expect((await s.state()).status).toBe("Copied Spin");
  await s.select("cube");
  await s.run("inspector.paste-component-values", { component: "game.Spin" });
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(2);
  await s.run("edit.undo");
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(0.65);
});

test("locked, the Inspector keeps showing its Entities while the Selection changes", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.run("inspector.toggle-lock");
  await s.select("ball");
  expect(await s.find("button", "Marker")).toBeDefined();
  expect((await s.find("button", "Lock Inspector")).states).toContain("checked");
  await s.run("inspector.toggle-lock");
  expect((await s.nodes()).some((n) => n.name === "Marker")).toBe(false);
});

test("the Selection and a locked Inspector follow their Entities through a rename, its undo and one by another client", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.run("inspector.toggle-lock");
  await s.select("ball");
  const rename = (entity: string, name: string) =>
    s.mainClient.call("world.apply", {
      ops: [{ op: "insert", entity, components: { "icicle.SceneId": name } }],
    });
  const locked = async () => {
    expect(await s.find("button", "Marker")).toBeDefined();
    const { id } = await s.find("textbox", "Name");
    return s.tree.findLayout(id)?.node.textInput?.value;
  };
  for (const [step, name] of [
    [() => s.run("entity.rename", { entity: "cube", name: "crate" }), "crate"],
    [() => s.run("edit.undo"), "cube"],
    [() => s.run("edit.redo"), "crate"],
    [() => rename("crate", "box"), "box"],
  ] as const) {
    await step();
    await s.settle();
    expect(await locked()).toBe(name);
  }
  // It shows nothing else on the way.
  await rename("box", "case");
  for (let i = 0; i < 8; i++) {
    expect(["box", "case"]).toContain(await locked());
    s.editor.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 0));
  }
  expect(await locked()).toBe("case");
  await rename("ball", "orb");
  await s.settle();
  expect((await s.state()).selection).toEqual({ entities: ["orb"], active: "orb" });
});

test("a rename in the Play App holds while playing, and after Stop the lock and the Selection are main's again", async () => {
  const h = await projectEditor();
  const title = async () => {
    await h.frames(6);
    const { id } = await h.find("textbox", "Name");
    return h.tree.findLayout(id)?.node.textInput?.value;
  };
  await h.run("selection.set", { entities: ["cube"] });
  await h.run("inspector.toggle-lock");
  await h.run("play.toggle");
  await h.frames(6);
  await h.endpoint("play").call("world.apply", {
    ops: [{ op: "insert", entity: "cube", components: { "icicle.SceneId": "crate" } }],
  });
  expect(await title()).toBe("crate");
  expect((await h.state()).selection.entities).toEqual(["crate"]);
  await h.run("play.toggle");
  expect(await title()).toBe("cube");
  expect((await h.state()).selection.entities).toEqual(["cube"]);
});

test("an Asset the Inspector shows stays when another client renames the selected Entity", async () => {
  const h = await projectEditor();
  await h.run("selection.set", { entities: ["cube"] });
  await h.run("assets.select", { paths: ["scenes/main.scene.toml"] });
  await h.frames(4);
  const named = async () =>
    (await h.nodes()).some((n) => n.role === "textbox" && n.name === "Name");
  expect(await named()).toBe(false);
  await h.main.call("world.apply", {
    ops: [{ op: "insert", entity: "cube", components: { "icicle.SceneId": "crate" } }],
  });
  await h.frames(6);
  expect((await h.state()).selection.entities).toEqual(["crate"]);
  expect(await named()).toBe(false);
});

test("the name field renames the Entity's Scene Id and keeps it selected", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.click(await s.find("textbox", "Name"));
  await s.input({ kind: "key", key: "a", code: "KeyA", modifiers: 2 });
  await s.type("crate");
  await s.key("Enter");
  expect(await s.component("crate", "game.Spin")).toBeDefined();
  expect((await s.state()).selection.entities).toEqual(["crate"]);
  await s.run("edit.undo");
  expect(await s.component("cube", "game.Spin")).toBeDefined();
  expect((await s.state()).selection.entities).toEqual(["cube"]);
});

test("the eye hides and shows the selected Entities", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.click(await s.find("button", "Visible"));
  expect(await s.component("cube", "icicle.Visibility")).toEqual({ mode: "hidden" });
  expect((await s.find("button", "Visible")).states).not.toContain("checked");
  await s.click(await s.find("button", "Visible"));
  expect(await s.component("cube", "icicle.Visibility")).toEqual({ mode: "inherited" });
});

test("an asset field shows its reference by file and name and picks from the Project's Assets of its kind", async () => {
  const s = await inspecting();
  await s.mainClient.call("world.apply", {
    ops: [
      {
        op: "mutate",
        entity: "cube",
        components: { "game.Spin": { mesh: "game.mesh:models/cube.glb#mesh/Cube" } },
      },
    ],
  });
  await s.select("cube");
  expect(await s.inside(await s.field("Mesh"))).toContain("cube › Cube");
  await s.click(await s.field("Mesh"));
  expect((await s.state()).focus.popup).toBe("quick-pick");
  const ball = (await s.nodes()).find((n) => n.name === "ball › Ball, Mesh");
  expect(ball).toBeDefined();
  await s.click(ball as EditorUiNode);
  expect((await s.component("cube", "game.Spin"))?.mesh).toBe(
    "game.mesh:models/ball.glb#mesh/Ball",
  );
  expect((await s.state()).undo.undoLabel).toBe("Change Mesh");
});

test("an asset field shows a reference by Asset Id as its file's name, and one no file has as missing with the id", async () => {
  const s = await inspecting();
  const shown = async (mesh: string) => {
    await s.mainClient.call("world.apply", {
      ops: [{ op: "mutate", entity: "cube", components: { "game.Spin": { mesh } } }],
    });
    await s.select("cube");
    return s.inside(await s.field("Mesh"));
  };
  expect(await shown("game.mesh:cane1aaaaa#mesh/Cone")).toContain("cone › Cone");
  expect(await shown("game.mesh:gane1aaaaa#mesh/Cone")).toEqual(["Missing", "gane1aaaaa"]);
  expect((await s.field("Mesh")).name).toBe("Mesh: Missing gane1aaaaa, Mesh");
});

test("an asset field takes an Asset of its kind dragged onto it, as one Undo Group, and no other", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.run("assets.open", { path: "models" });
  const mesh = async () => (await s.component("cube", "game.Spin"))?.mesh;
  const drag = async (name: string, drop: boolean) => {
    const from = s.at(await s.find("gridcell", name));
    const to = s.at(await s.field("Mesh"));
    const move = (p: number[]) => ({
      kind: "pointer",
      phase: "move",
      x: p[0],
      y: p[1],
      buttons: 1,
    });
    await s.input(
      { kind: "pointer", phase: "down", x: from[0], y: from[1] },
      move([1, 1]),
      move(to),
    );
    const over = s.dragTarget();
    await s.input({ kind: "pointer", phase: drop ? "up" : "cancel", x: to[0], y: to[1] });
    return over;
  };
  expect(await drag("ball, Mesh", true)).toBe((await s.field("Mesh")).id);
  expect(await mesh()).toBe("game.mesh:models/ball.glb");
  expect((await s.state()).undo.undoLabel).toBe("Change Mesh");
  await s.run("edit.undo");
  expect(await mesh()).toBe(null);
  await s.run("assets.open", { path: "" });
  expect(await drag("readme, File", true)).toBe(null);
  expect(await mesh()).toBe(null);
});

test("an asset field left unset shows None at its default, with no Reset to Default", async () => {
  const s = await inspecting();
  await s.select("cube");
  const mesh = await s.field("Mesh");
  expect(await s.inside(mesh)).toContain("None");
  const resets = (await s.nodes()).filter(
    (n) => n.name === "Reset to Default" && Math.abs(n.rect.y - mesh.rect.y) < mesh.rect.height,
  );
  expect(resets).toEqual([]);
});

test("a collapsed card stays collapsed in the next session", async () => {
  const written: [string, string, unknown][] = [];
  const store: UserPreferenceStore = {
    readSettings: async () => ({ inspector: { collapsed: ["game.Marker"] } }),
    writeSetting: async (table, key, value) => {
      written.push([table, key, value]);
      return true;
    },
    writeSettings: async () => true,
    listThemes: async () => [],
    writeTheme: async () => "",
    deleteTheme: async () => {},
  };
  const s = await inspecting(store);
  await s.select("cube");
  expect((await s.find("button", "Marker")).states).not.toContain("expanded");
  expect((await s.nodes()).some((n) => n.name === "Mode")).toBe(false);
  await s.click(await s.find("button", "Spin"));
  expect(written).toContainEqual(["inspector", "collapsed", ["game.Marker", "game.Spin"]]);
  expect((await s.nodes()).some((n) => n.name === "Speed")).toBe(false);
});

test("with nothing selected the Inspector is titled with the open Scene's name", async () => {
  const h = await projectEditor();
  const heads = (await h.nodes()).filter((n) => n.id.includes("/inspector-head/"));
  expect(heads.map((n) => n.name)).toContain("main");
});

test("the header shows the icon the Hierarchy gives the Entity, and a card its Component's", async () => {
  const h = await projectEditor();
  await h.main.call("world.apply", {
    ops: [{ op: "insert", entity: "cube", components: { "icicle.SceneInstance": {} } }],
  });
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(4);
  const icons = (n: Optional<UiNode>): string[] => [
    ...(n?.icon ? [n.icon.name] : []),
    ...(n?.children ?? []).flatMap(icons),
  ];
  expect(icons(h.tree.findKey("inspector-head")?.node)[0]).toBe("scene");
  expect(icons(h.tree.findKey("card-icicle.SceneInstance")?.node)).toContain("scene");
  expect(icons(h.tree.findKey("card-icicle.Transform")?.node)).toContain("transform");
});

test("an asset field shows the Thumbnail of the Asset it refers to", async () => {
  const s = await inspecting();
  await s.mainClient.call("world.apply", {
    ops: [
      {
        op: "insert",
        entity: "cube",
        components: { "game.Prop": { model: "icicle.mesh:models/cube.glb#mesh/Cube" } },
      },
    ],
  });
  await s.select("cube");
  await s.settle();
  const model = await s.field("Model");
  expect(s.tree.findNode(`${model.id}/thumbnail`)?.image?.source).toMatchObject({
    cacheKey: "thumbnail:icicle.mesh:models/cube.glb#mesh/Cube:cafe",
  });
});

test("an asset field draws its Thumbnail again once asset.file_changes tells of a change to the file", async () => {
  let hash = "cafe";
  let changes = { paths: [] as string[], cursor: 1 };
  const s = await inspecting(undefined, {
    "render.thumbnail": () => ({ pixelHash: hash, preview: { base64: THUMBNAIL } }),
    "asset.file_changes": () => changes,
  });
  await s.mainClient.call("world.apply", {
    ops: [
      {
        op: "insert",
        entity: "cube",
        components: { "game.Prop": { model: "icicle.mesh:models/cube.glb#mesh/Cube" } },
      },
    ],
  });
  await s.select("cube");
  await s.settle();
  const shown = async () => {
    const model = await s.field("Model");
    return (s.tree.findNode(`${model.id}/thumbnail`)?.image?.source as { cacheKey: string })
      ?.cacheKey;
  };
  expect(await shown()).toBe("thumbnail:icicle.mesh:models/cube.glb#mesh/Cube:cafe");
  hash = "beef";
  await s.settle(0.3);
  expect(await shown()).toBe("thumbnail:icicle.mesh:models/cube.glb#mesh/Cube:cafe");
  changes = { paths: ["models/cube.glb"], cursor: 2 };
  await expect
    .poll(async () => {
      await s.settle(0.3);
      return shown();
    })
    .toBe("thumbnail:icicle.mesh:models/cube.glb#mesh/Cube:beef");
});

test("a field's context menu copies its value and pastes it onto another Entity's field as one Undo Group", async () => {
  const s = await inspecting();
  /** A right click on the field's label. */
  const menu = async (field: string) => {
    const { rect } = await s.find("slider", field);
    const [x, y] = [rect.x - 60, rect.y + rect.height / 2];
    await s.input(
      { kind: "pointer", phase: "down", x, y, button: 2 },
      { kind: "pointer", phase: "up", x, y, button: 2 },
    );
  };
  await s.select("ball");
  await menu("Speed");
  const items = (await s.nodes()).filter((n) => n.role === "menuitem").map((n) => n.name);
  expect(items).toEqual(["Reset Value", "Copy Value", "Paste Value", "Copy Field Path"]);
  await s.click(await s.find("menuitem", "Copy Value"));
  expect((await s.state()).status).toBe("Copied Speed");

  await s.select("cube");
  await menu("Speed");
  await s.click(await s.find("menuitem", "Paste Value"));
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(2);
  expect((await s.state()).undo).toMatchObject({ undoLabel: "Paste Value", depth: 1 });
  await s.run("edit.undo");
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(0.65);
});

test("Shift+F10 and the ContextMenu key open the focused field's context menu below it, its first item highlighted", async () => {
  const s = await inspecting();
  await s.select("ball");
  const speed = await s.find("slider", "Speed");
  await s.click(speed);
  for (const [k, modifiers] of [
    ["ContextMenu", 0],
    ["F10", 1],
  ] as const) {
    await s.input({ kind: "key", key: k, code: k, modifiers });
    const items = (await s.nodes()).filter((n) => n.role === "menuitem");
    expect(
      items.map((n) => n.name),
      k,
    ).toEqual(["Reset Value", "Copy Value", "Paste Value", "Copy Field Path"]);
    expect(items[0]?.states).toContain("focused");
    expect(items[0]?.rect.y).toBeGreaterThan(speed.rect.y + speed.rect.height);
    await s.key("Escape");
    // The menu fades out, and the focus goes back to the field, which left editing.
    await s.settle(0.3);
  }
  await s.input({ kind: "key", key: "F10", code: "F10", modifiers: 1 });
  await s.input({ kind: "key", key: "Enter", code: "Enter" });
  expect((await s.component("ball", "game.Spin"))?.speed).toBe(0.65);
});

test("a vector field's value copies as text and pastes from text, and the field path names its Component", async () => {
  const s = await inspecting();
  await s.select("cube");
  const field = "icicle.Transform/translation";
  await s.run("inspector.paste-value", { field, text: "1, 2, 3" });
  expect((await s.component("cube", "icicle.Transform"))?.translation).toEqual([1, 2, 3]);
  expect((await s.run("inspector.copy-value", { field })).result).toEqual({ text: "1, 2, 3" });
  expect((await s.run("inspector.copy-field-path", { field })).result).toEqual({
    text: "icicle.Transform.translation",
  });
  await expect(s.run("inspector.paste-value", { field, text: "1, 2" })).rejects.toMatchObject({
    kind: "editor.command_failed",
  });
  await s.run("inspector.reset-value", { field });
  expect((await s.component("cube", "icicle.Transform"))?.translation).toEqual([0, 0, 0]);
});

test("a command run while a field is being edited commits the field first", async () => {
  const s = await inspecting();
  await s.select("cube");
  await s.click(await s.find("slider", "Speed"));
  await s.type("2.5");
  await s.run("viewport.toggle-grid");
  expect((await s.component("cube", "game.Spin"))?.speed).toBe(2.5);
});

test("the Quick Picks of Add Component and of an asset field open below the button that asked, at least 320 wide and 8 inside the window", async () => {
  const s = await inspecting();
  await s.select("cube");
  const box = async () => (await s.nodes()).find((n) => n.id === "shell/palette/box");
  for (const button of [await s.find("button", "Add Component"), await s.field("Mesh")]) {
    await s.click(button);
    const width = Math.max(button.rect.width, 320);
    expect((await box())?.rect).toMatchObject({
      x: Math.min(button.rect.x, 1600 - 8 - width),
      y: button.rect.y + button.rect.height + 4,
      width,
    });
    await s.key("Escape");
  }
});

test("a card's ⋯ opens its menu below it on press, and a right click at the pointer", async () => {
  const s = await inspecting();
  await s.select("cube");
  const more = await s.find("button", "Component Actions");
  const menu = () => s.tree.findLayout("shell/menu-0");
  const items = async () => (await s.nodes()).filter((n) => n.role === "menuitem");
  const at = { x: more.rect.x + 10, y: more.rect.y + 10 };
  await s.input({ kind: "pointer", phase: "down", ...at });
  expect(menu()?.y).toBe(more.rect.y + more.rect.height + 4);
  expect((await items()).filter((n) => n.states.includes("selected"))).toEqual([]);
  await s.input({ kind: "pointer", phase: "up", ...at });
  await s.key("Escape");
  await s.settle(1);

  const head = await s.find("button", "Transform");
  const point = { x: head.rect.x + 30, y: head.rect.y + 10 };
  await s.input(
    { kind: "pointer", phase: "down", ...point, button: 2 },
    { kind: "pointer", phase: "up", ...point, button: 2 },
  );
  expect([menu()?.x, menu()?.y]).toEqual([point.x, point.y + 2]);
});

test("an asset field takes a pasted Asset Id, path or reference, and no other text", async () => {
  const s = await inspecting();
  await s.select("cube");
  const field = "game.Spin/mesh";
  const mesh = async () => (await s.component("cube", "game.Spin"))?.mesh;
  for (const [text, ref] of [
    ["cane1aaaaa", "game.mesh:models/cone.glb#mesh/Ball"],
    ["models/cube.glb", "game.mesh:models/cube.glb#mesh/Cube"],
    ["game.mesh:models/ball.glb#mesh/Ball", "game.mesh:models/ball.glb#mesh/Ball"],
  ] as const) {
    await s.run("inspector.paste-value", { field, text });
    expect(await mesh(), text).toBe(ref);
  }
  for (const text of ["gane1aaaaa", "models/gone.glb", "icicle.texture:models/cube.glb"]) {
    await expect(s.run("inspector.paste-value", { field, text }), text).rejects.toMatchObject({
      kind: "editor.command_failed",
    });
  }
});

test("an asset field's menu copies the id, reference and path of its Asset, and without one its value", async () => {
  const s = await inspecting();
  const menu = async (mesh: string | null) => {
    await s.mainClient.call("world.apply", {
      ops: [{ op: "mutate", entity: "cube", components: { "game.Spin": { mesh } } }],
    });
    await s.select("cube");
    await s.settle();
    const [x, y] = s.at(await s.field("Mesh"));
    const at = { x, y, button: 2 };
    await s.input(
      { kind: "pointer", phase: "down", ...at },
      { kind: "pointer", phase: "up", ...at },
    );
    const items = (await s.nodes()).filter((n) => n.role === "menuitem");
    const names = items.map((n) => (n.states.includes("disabled") ? `(${n.name})` : n.name));
    await s.key("Escape");
    return names;
  };
  expect(await menu("game.mesh:cane1aaaaa#mesh/Cone")).toEqual([
    "Reset Value",
    "Paste Value",
    "Copy Asset ID",
    "Copy Reference",
    "Copy Path",
    "Copy Field Path",
  ]);
  // One no file has still has its id.
  expect((await menu("game.mesh:gane1aaaaa")).slice(2, 5)).toEqual([
    "Copy Asset ID",
    "Copy Reference",
    "(Copy Path)",
  ]);
  expect(await menu(null)).toEqual(["Reset Value", "Copy Value", "Paste Value", "Copy Field Path"]);
});
