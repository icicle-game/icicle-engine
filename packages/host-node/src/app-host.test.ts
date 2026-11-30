import { mkdir, mkdtemp, readdir, readFile, rm, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
  createHostInputQueue,
  createInspectionClient,
  defineMethod,
  definePlugin,
  defineSystem,
  type Host,
  type HostAppsChanged,
  type Optional,
  type PresentationTarget,
  SceneId,
  schema,
  Update,
} from "@icicle-engine/core";
import { afterEach, expect, onTestFinished, test, vi } from "vitest";
import { type AppHost, createAppHost } from "./app-host.ts";

const game = definePlugin({ name: "game", build() {} });

let host: Optional<AppHost>;
afterEach(async () => {
  await host?.close();
  host = undefined;
});

test("host.create_app makes an App of its own, reached at its appId beside main", async () => {
  host = await createAppHost({ game });
  const main = createInspectionClient(host.connect("main"));
  const created = await main.call("host.create_app", { appId: "play", mode: "play" });
  const play = createInspectionClient(host.connect("play"));
  expect((await play.call("app.info")).instance).toBe(created.instance);
  expect((await main.call("app.info")).instance).not.toBe(created.instance);
  expect(await play.call("host.apps")).toMatchObject([
    { appId: "main", role: "game" },
    { appId: "play", role: "game", mode: "play", status: "running" },
  ]);
});

test("an aborted signal ends the connection: its subscriptions are read no more and its calls fail", async () => {
  let reads = 0;
  const feed = defineMethod({
    id: "game.feed",
    summary: "Counts its reads.",
    effect: "read",
    params: schema.object({ since: schema.optional(schema.integer()) }),
    result: schema.object({ cursor: schema.integer() }),
    handle: () => ({ cursor: ++reads }),
  });
  host = await createAppHost({
    game: definePlugin({ name: "game", register: [feed] }),
    paused: true,
  });
  const ended = new AbortController();
  const main = createInspectionClient(
    host.connect("main", { notify: () => {}, signal: ended.signal }),
  );
  const other = createInspectionClient(host.connect("main"));
  await main.call("rpc.subscribe", { method: "game.feed" });
  await other.call("app.step");
  expect(reads).toBeGreaterThan(1);

  const heard = changesOf(host, ended.signal);
  await other.call("app.resume");
  expect(heard).toEqual([["main running 0"]]);
  await other.call("app.pause");

  const before = reads;
  ended.abort();
  await other.call("app.step");
  await other.call("app.resume");
  await other.call("app.pause");
  expect(reads).toBe(before);
  expect(heard).toEqual([["main running 0"], ["main paused 0"]]);
  for (const method of ["app.info", "host.apps"]) {
    await expect(main.call(method)).rejects.toMatchObject({ kind: "icicle.disconnected" });
  }
});

test("host.create_app with sceneFrom starts from another App's World, saved in memory", async () => {
  host = await createAppHost({ game, mode: "edit" });
  const main = createInspectionClient(host.connect("main"));
  await main.call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await main.call("host.create_app", { appId: "play", mode: "play", sceneFrom: "main" });
  const play = createInspectionClient(host.connect("play"));
  const ids = async (client: typeof main) =>
    ((await client.call("scene.save")).scene?.entities ?? []).map((e) => e.id);
  expect(await ids(play)).toEqual(["lamp"]);
  await play.call("world.spawn_entity", { components: {}, sceneId: "ball" });
  expect(await ids(main)).toEqual(["lamp"]);
  await expect(
    main.call("host.create_app", { appId: "other", mode: "play", sceneFrom: "gone" }),
  ).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "sceneFrom",
    candidates: ["main", "play"],
  });
});

test("host.create_app fails at scene for a Project path that names no file, or no Scene", async () => {
  const root = await mkdtemp(join(tmpdir(), "icicle-"));
  onTestFinished(() => rm(root, { recursive: true }));
  await writeFile(join(root, "bad.scene"), "= 1");
  await writeFile(
    join(root, "lamp.scene"),
    'format = "icicle.scene@1"\n[[entities]]\nid = "lamp"\n',
  );
  host = await createAppHost({ game, root });
  const main = createInspectionClient(host.connect("main"));
  for (const [scene, kind] of [
    ["gone.scene", "icicle.unknown_name"],
    ["bad.scene", "icicle.invalid_params"],
  ] as const) {
    await expect(
      main.call("host.create_app", { appId: "play", mode: "play", scene }),
    ).rejects.toMatchObject({ kind, path: "scene", message: expect.stringContaining(scene) });
  }
  await main.call("host.create_app", { appId: "play", mode: "play", scene: "lamp.scene" });
  const { scene } = await createInspectionClient(host.connect("play")).call("scene.save");
  expect(scene?.entities.map((e) => e.id)).toEqual(["lamp"]);
});

test("host.dispose_app drops the App: its endpoint keeps only the Host Methods until its appId is made again", async () => {
  host = await createAppHost({ game });
  const play = createInspectionClient(host.connect("play"));
  const first = await play.call("host.create_app", { appId: "play", mode: "play" });
  await expect(play.call("host.create_app", { appId: "play", mode: "play" })).rejects.toMatchObject(
    { kind: "icicle.bad_state" },
  );
  expect(await play.call("host.dispose_app", { appId: "play" })).toBe(null);
  expect((await play.call("host.apps")).map((a) => a.appId)).toEqual(["main"]);
  await expect(play.call("app.info")).rejects.toMatchObject({ kind: "icicle.method_not_found" });
  await expect(play.call("host.dispose_app", { appId: "play" })).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    candidates: ["main"],
  });
  const second = await play.call("host.create_app", { appId: "play", mode: "play" });
  expect((await play.call("app.info")).instance).toBe(second.instance);
  expect(second.instance).not.toBe(first.instance);
});

test("the Editor App runs its own Plugin, listed with role editor, and reaches the Game Apps only through connect", async () => {
  const seen: string[] = [];
  const editor = (appHost: AppHost) =>
    definePlugin({
      name: "studio",
      register: [
        defineMethod({
          id: "studio.peek",
          summary: "Reads the Instance Id of the App main through the Editor's connection.",
          effect: "read",
          params: schema.empty(),
          result: schema.string(),
          async handle() {
            const { instance } = await createInspectionClient(appHost.connect("main")).call(
              "app.info",
            );
            seen.push(instance);
            return instance;
          },
        }),
      ],
    });
  host = await createAppHost({ game, mode: "edit", editor });
  const agent = createInspectionClient(host.connect("editor"));
  expect(await agent.call("host.apps")).toMatchObject([
    { appId: "main", role: "game", mode: "edit", game: "game" },
    { appId: "editor", role: "editor", mode: "play", game: "studio" },
  ]);
  const { instance } = await createInspectionClient(host.connect("main")).call("app.info");
  expect(await agent.call("studio.peek" as never)).toBe(instance);
  expect(seen).toEqual([instance]);
});

test("lend gives each App its own Host input and presentation targets, and the native window's Host Methods answer on every endpoint", async () => {
  const inputs = new Map<string, unknown>();
  const seen: Host[] = [];
  const recording = definePlugin({
    name: "game",
    build() {},
    start: ({ host: h }) => void seen.push(h),
  });
  const native = new Map<string, PresentationTarget>();
  host = await createAppHost({
    game: recording,
    mode: "edit",
    lend(appId) {
      const input = createHostInputQueue();
      inputs.set(appId, input);
      return appId === "main" ? { input, presentationTargets: native } : { input };
    },
    nativeWindow: { setInputFocus: () => null },
  });
  await host.create({ appId: "play", mode: "play" });
  const [main, played] = seen;
  expect(main?.input).toBe(inputs.get("main"));
  expect(played?.input).toBe(inputs.get("play"));
  expect(main?.presentationTargets).toBe(native);
  expect(played?.presentationTargets?.get("main")).toBeDefined();
  const play = createInspectionClient(host.connect("play"));
  expect(await play.call("host.set_input_focus", { appId: "play", window: "main" })).toBe(null);
});

test("each frame Steps the Game Apps first and the Editor App last, whatever order they were made in", async () => {
  const order: string[] = [];
  const marking = (name: string) =>
    definePlugin({
      name,
      build: (app) =>
        void app.addSystems(Update, [
          defineSystem({ id: `${name}.mark`, run: () => void order.push(name) }),
        ]),
    });
  let frame: Optional<(now: number) => void>;
  host = await createAppHost({
    game: marking("game"),
    editor: () => marking("studio"),
    requestFrame: (callback) => {
      frame = callback;
    },
  });
  await host.create({ appId: "play", mode: "play" });
  frame?.(0);
  expect(order).toEqual(["game", "game", "studio"]);
});

/** A new directory, removed after the test. */
async function directory(): Promise<string> {
  const dir = await mkdtemp(join(tmpdir(), "icicle-app-host-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

/** A Project whose Game is a plain module, in a new directory. */
async function projectDir(
  source = 'export default { name: "game", build() {} };\n',
): Promise<string> {
  const root = await directory();
  await writeFile(join(root, "game.js"), source);
  await writeFile(
    join(root, "project.icicle"),
    'format = "icicle.project@2"\ngame = "icicle.script:game.js"\nassets = "assets"\ncode = "src"\n',
  );
  return root;
}

test("a Host made without a Game has only its Editor App, and host.project fails until a Project opens", async () => {
  host = await createAppHost({ mode: "edit", editor: () => game });
  expect(host.project).toBeUndefined();
  const editor = createInspectionClient(host.connect("editor"));
  expect((await editor.call("host.apps")).map((a) => a.appId)).toEqual(["editor"]);
  await expect(editor.call("host.project")).rejects.toMatchObject({ kind: "icicle.bad_state" });
  await expect(host.create({ appId: "play", mode: "play" })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
});

test("open drops every Game App, points the Host at another Project and starts its main there; open with none leaves only the Editor App", async () => {
  const first = await projectDir();
  const second = await projectDir();
  let changes = 0;
  host = await createAppHost({
    game: first,
    mode: "edit",
    editor: () => game,
    onAppsChanged: () => void changes++,
  });
  await host.create({ appId: "play", mode: "play" });
  const main = createInspectionClient(host.connect("main"));
  const before = (await main.call("app.info")).instance;

  changes = 0;
  await host.open(second);
  expect(host.project?.root).toBe(second);
  expect(host.apps().map((a) => [a.appId, a.mode])).toEqual([
    ["editor", "play"],
    ["main", "edit"],
  ]);
  expect((await main.call("app.info")).instance).not.toBe(before);
  expect(await main.call("host.project")).toMatchObject({ gamePath: "game.js" });
  expect(changes).toBeGreaterThan(0);

  await host.open(undefined);
  expect(host.project).toBeUndefined();
  expect(host.apps().map((a) => a.appId)).toEqual(["editor"]);
  await expect(main.call("host.project")).rejects.toMatchObject({ kind: "icicle.bad_state" });
});

test("open of a directory that is no Project fails and leaves the Host as it was", async () => {
  const first = await projectDir();
  host = await createAppHost({ game: first, mode: "edit" });
  const empty = await directory();
  await expect(host.open(empty)).rejects.toMatchObject({ kind: "icicle.invalid_input" });
  await expect(host.open(join(empty, "gone"))).rejects.toMatchObject({
    kind: "icicle.invalid_input",
  });
  expect(host.project?.root).toBe(first);
  expect(host.apps().map((a) => a.appId)).toEqual(["main"]);
});

test("host.import_files copies files into a folder of the Project's directories, numbering a repeated name, and lists what it could not copy", async () => {
  const root = await directory();
  await writeFile(join(root, "game.js"), 'export default { name: "game", build() {} };\n');
  await writeFile(
    join(root, "project.icicle"),
    'format = "icicle.project@2"\ngame = "icicle.script:game.js"\nassets = "assets"\ncode = "src"\n',
  );
  const outside = await directory();
  const crate = join(outside, "crate.png");
  await writeFile(crate, "crate");
  const missing = join(outside, "gone.png");
  host = await createAppHost({ game: root });
  const client = createInspectionClient(host.connect("main"));

  const result = await client.call("host.import_files", {
    paths: [crate, crate, missing, "crate.png"],
    folder: "assets/textures/props",
  });
  expect(result).toEqual({
    imported: [
      { source: crate, path: "assets/textures/props/crate.png" },
      { source: crate, path: "assets/textures/props/crate-2.png" },
    ],
    failed: [
      { source: missing, error: expect.stringContaining("gone.png") },
      { source: "crate.png", error: expect.stringContaining("absolute") },
    ],
  });
  expect(await readFile(join(root, "assets/textures/props/crate-2.png"), "utf8")).toBe("crate");
  expect(
    (await client.call("host.import_files", { paths: [crate], folder: "assets" })).imported,
  ).toEqual([{ source: crate, path: "assets/crate.png" }]);
  const level = join(outside, "level.v2.scene");
  const settings = join(outside, "crate.png.import");
  await writeFile(level, "");
  await writeFile(settings, "");
  expect(
    (
      await client.call("host.import_files", {
        paths: [level, level, settings, settings],
        folder: "assets",
      })
    ).imported.map((i) => i.path),
  ).toEqual([
    "assets/level.v2.scene",
    "assets/level.v2-2.scene",
    "assets/crate.png.import",
    "assets/crate-2.png.import",
  ]);
  await symlink(outside, join(root, "assets/link"));
  for (const folder of [
    "",
    ".",
    "other",
    "assets/../other",
    "../elsewhere",
    "/abs",
    "assets/.hidden",
    "assets/link",
    "assets/link/in",
  ]) {
    await expect(
      client.call("host.import_files", { paths: [crate], folder }),
      folder,
    ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "folder" });
  }
  expect((await readdir(outside)).sort()).toEqual([
    "crate.png",
    "crate.png.import",
    "level.v2.scene",
  ]);
});

test("host.reveal shows a Project path in the system's file manager, host.open_code opens a Script in the code editor, and host.pick_files gives what the user picks; a Host without system files has neither", async () => {
  const root = await directory();
  await writeFile(join(root, "game.js"), 'export default { name: "game", build() {} };\n');
  await writeFile(
    join(root, "project.icicle"),
    'format = "icicle.project@2"\ngame = "icicle.script:game.js"\nassets = "assets"\ncode = "src"\n',
  );
  await mkdir(join(root, "assets"));
  await writeFile(join(root, "assets/crate.png"), "crate");
  await mkdir(join(root, "src"));
  await writeFile(join(root, "src/a.ts"), "");
  await writeFile(join(root, "src/a.desktop"), "");
  const code: string[][] = [];
  const shown: [string, boolean][] = [];
  const picked: unknown[] = [];
  host = await createAppHost({
    game: root,
    systemFiles: {
      reveal: async (path, directory) => void shown.push([path, directory]),
      openCode: async (path, at) => void code.push([path, at]),
      pick: async (options) => {
        picked.push(options);
        return ["/home/ada/crate.png"];
      },
    },
  });
  const client = createInspectionClient(host.connect("main"));
  expect(await client.call("host.reveal", { path: "assets/crate.png" })).toBe(null);
  expect(await client.call("host.reveal", { path: "" })).toBe(null);
  expect(shown).toEqual([
    [join(root, "assets/crate.png"), false],
    [root, true],
  ]);
  for (const path of ["assets/gone.png", "../elsewhere", "/abs"]) {
    await expect(client.call("host.reveal", { path })).rejects.toMatchObject({ path: "path" });
  }
  await writeFile(join(root, "src/..\\a.ts"), "");
  expect(await client.call("host.open_code", { path: "src/a.ts" })).toBe(null);
  expect(code).toEqual([[join(root, "src/a.ts"), root]]);
  for (const path of [
    "src/gone.ts",
    "src/a.desktop",
    "game.js",
    "src/../game.js",
    "/abs.ts",
    "src/..\\a.ts",
  ]) {
    await expect(client.call("host.open_code", { path })).rejects.toMatchObject({
      kind: "icicle.unknown_name",
    });
  }
  expect(await client.call("host.pick_files", { multiple: true })).toEqual({
    paths: ["/home/ada/crate.png"],
  });
  expect(picked).toEqual([{ folder: false, multiple: true }]);
  await host.close();

  host = await createAppHost({ game: root });
  const names = (await createInspectionClient(host.connect("main")).call("rpc.discover")).methods;
  expect(names.map((m) => m.name)).not.toContain("host.reveal");
  expect(names.map((m) => m.name)).not.toContain("host.pick_files");
});

test("host.reveal with root themes shows the user's Theme folder, made if missing, and nothing outside it", async () => {
  const themes = join(await directory(), "editor", "themes");
  const shown: [string, boolean][] = [];
  host = await createAppHost({
    game,
    userThemes: themes,
    systemFiles: {
      reveal: async (path, directory) => void shown.push([path, directory]),
      openCode: async () => {},
      pick: async () => [],
    },
  });
  const client = createInspectionClient(host.connect("main"));
  expect(await client.call("host.reveal", { path: "", root: "themes" })).toBe(null);
  expect(shown).toEqual([[themes, true]]);
  for (const path of ["..", "../../settings.toml", "/etc"]) {
    await expect(client.call("host.reveal", { path, root: "themes" })).rejects.toMatchObject({
      path: "path",
    });
  }
  await expect(
    client.call("host.reveal", { path: "", root: "home" as never }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params" });
});

test("host.import_files needs a Project", async () => {
  host = await createAppHost({ game });
  await expect(
    createInspectionClient(host.connect("main")).call("host.import_files", {
      paths: [],
      folder: "assets",
    }),
  ).rejects.toMatchObject({ kind: "icicle.bad_state" });
});

test("the Executor flags build the Game Apps, not the Editor App, whose Plugin no Task Pool Worker can import", async () => {
  const root = await directory();
  await writeFile(join(root, "game.ts"), 'export default { name: "game", build() {} };\n');
  host = await createAppHost({
    game: join(root, "game.ts"),
    executor: "parallel",
    workers: 1,
    editor: () => game,
  });
  await host.create({ appId: "play", mode: "play" });
  expect(host.apps().map(({ appId, executor }) => [appId, executor])).toEqual([
    ["main", "parallel"],
    ["editor", "single"],
    ["play", "parallel"],
  ]);
});

const sceneOf = (id: string) => `format = "icicle.scene@1"\n\n[[entities]]\nid = "${id}"\n`;
const client = (appId: string) => createInspectionClient((host as AppHost).connect(appId));
const sceneIds = async (appId: string) =>
  ((await client(appId).call("scene.save")).scene?.entities ?? []).map((e) => e.id);

test("a baked Project's Apps load every Scene of its directories from its baked file", async () => {
  const root = await projectDir();
  await mkdir(join(root, "baked"));
  await mkdir(join(root, "assets"));
  await writeFile(
    join(root, "baked/manifest.json"),
    JSON.stringify({
      format: "icicle.assetManifest@1",
      assets: { "assets/other.scene": "00.bin", "assets/gone.scene": "01.bin" },
      ids: {},
    }),
  );
  await writeFile(join(root, "baked/00.bin"), sceneOf("baked"));
  await writeFile(join(root, "assets/other.scene"), sceneOf("source"));
  host = await createAppHost({ game: root });
  for (const scene of ["assets/other.scene", join(root, "assets/other.scene")]) {
    await host.create({ appId: "play", mode: "play", scene });
    expect(await sceneIds("play")).toEqual(["baked"]);
    await host.dispose("play");
  }
  for (const scene of ["assets/gone.scene", "assets/none.scene"]) {
    await expect(
      client("main").call("host.create_app", { appId: "play", mode: "play", scene }),
    ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "scene" });
  }
  await host.close();

  host = await createAppHost({ game: root, assets: join(root, "assets") });
  await host.create({ appId: "play", mode: "play", scene: "assets/other.scene" });
  expect(await sceneIds("play")).toEqual(["source"]);
});

test("host.create_app with sceneFrom holds that World alone, not what the Game spawns besides", async () => {
  const spawning = definePlugin({
    name: "game",
    start: ({ world }) => void world.spawn([SceneId, "spawned"]),
  });
  host = await createAppHost({ game: spawning });
  await host.create({ appId: "play", mode: "play", sceneFrom: "main" });
  expect(await sceneIds("play")).toEqual(["spawned"]);
});

/** The `apps` of each host.apps_changed the next calls cause, as appId, status and generation. */
function changesOf(appHost: AppHost, signal?: AbortSignal): string[][] {
  const heard: string[][] = [];
  appHost.connect("main", {
    signal,
    notify(text) {
      const { method, params } = JSON.parse(text) as HostAppsChanged;
      expect(method).toBe("host.apps_changed");
      heard.push(params.apps.map((a) => `${a.appId} ${a.status} ${a.generation}`));
    },
  });
  return heard;
}

test("a client that takes notifications hears host.apps_changed as Apps come, go, pause and resume", async () => {
  host = await createAppHost({ game, paused: true });
  const heard = changesOf(host);
  await client("main").call("host.create_app", { appId: "play", mode: "play" });
  await client("play").call("app.pause");
  await client("main").call("app.resume");
  await client("main").call("host.dispose_app", { appId: "play" });
  expect(heard).toEqual([
    ["main paused 0", "play running 0"],
    ["main paused 0", "play paused 0"],
    ["main running 0", "play paused 0"],
    ["main running 0"],
  ]);
  heard.length = 0;
  await host.close();
  expect(heard).toEqual([]);
});

test("a failing Step pauses the App, and host.apps_changed says why", async () => {
  const failing = definePlugin({
    name: "game",
    build: (app) =>
      void app.addSystems(Update, [
        defineSystem({
          id: "game.fail",
          run() {
            throw new Error("no fuel");
          },
        }),
      ]),
  });
  let frame: Optional<(now: number) => void>;
  host = await createAppHost({
    game: failing,
    requestFrame: (callback) => {
      frame = callback;
    },
  });
  const heard = changesOf(host);
  frame?.(0);
  expect(heard).toEqual([["main paused 0"]]);
  expect(host.apps()[0]?.lastError).toContain("no fuel");
});

/** A Game module whose Plugin is named `name`. */
const named = (name: string) => `export default { name: "${name}", build() {} };\n`;
/** The name of the Game Plugin the App `appId` runs, of those `named` made. */
const gameOf = async (appId: string) =>
  (await client(appId).call("registry.report")).plugins
    .map((plugin) => plugin.name)
    .find((name) => ["first", "second", "third", "fourth"].includes(name));

test("host.rebuild_app builds the App anew from its Game's files, with the same World, as the next generation", async () => {
  const root = await projectDir(named("first"));
  host = await createAppHost({ game: root, mode: "edit" });
  const main = client("main");
  await main.call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await main.call("app.pause");
  const before = await main.call("app.info");
  expect(await gameOf("main")).toBe("first");
  const heard = changesOf(host);

  await writeFile(join(root, "game.js"), named("second"));
  const rebuilt = await main.call("host.rebuild_app", { appId: "main" });
  expect(rebuilt).toMatchObject({ appId: "main", mode: "edit", generation: 1, status: "paused" });
  expect(rebuilt.instance).not.toBe(before.instance);
  expect(heard).toEqual([["main paused 1"]]);
  // The same client follows the App.
  expect((await main.call("app.info")).instance).toBe(rebuilt.instance);
  expect(await gameOf("main")).toBe("second");
  expect(await sceneIds("main")).toEqual(["lamp"]);
  // An App made later runs what the rebuild read.
  await writeFile(join(root, "game.js"), named("third"));
  await host.create({ appId: "play", mode: "play" });
  expect(await gameOf("play")).toBe("second");
  expect(await main.call("host.rebuild_app", { appId: "main" })).toMatchObject({ generation: 2 });
  expect(await gameOf("main")).toBe("third");

  await writeFile(join(root, "game.js"), named("fourth"));
  await host.open(root);
  expect(await gameOf("main")).toBe("fourth");
});

test("when host.rebuild_app fails the old App keeps running, lastError says why, and the next one that succeeds clears it", async () => {
  const root = await projectDir();
  host = await createAppHost({ game: root, mode: "edit" });
  const main = client("main");
  const { instance } = await main.call("app.info");
  const heard = changesOf(host);
  for (const bad of [
    "export default {",
    'export default { name: "game", build() {}, start() { throw new Error("no fuel"); } };\n',
  ]) {
    await writeFile(join(root, "game.js"), bad);
    await expect(main.call("host.rebuild_app", { appId: "main" })).rejects.toMatchObject({
      kind: "icicle.method_failed",
    });
    expect((await main.call("host.apps"))[0]).toMatchObject({
      instance,
      generation: 0,
      lastError: expect.any(String),
    });
  }
  expect((await main.call("host.apps"))[0]?.lastError).toContain("no fuel");
  expect(heard).toEqual([["main running 0"], ["main running 0"]]);
  await main.call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  // Apps made meanwhile run the build that works.
  await host.create({ appId: "play", mode: "play" });

  await writeFile(join(root, "game.js"), named("mended"));
  const rebuilt = await main.call("host.rebuild_app", { appId: "main" });
  expect(rebuilt).toMatchObject({ generation: 1 });
  expect(rebuilt.lastError).toBeUndefined();
  expect(await sceneIds("main")).toEqual(["lamp"]);
});

/** How often `appId`'s code changed since its build, as its Host tells it. */
const codeChanges = (appId: string) =>
  host?.apps().find((app) => app.appId === appId)?.codeChanges ?? 0;

test("a saved source file counts for every App built before it, host.apps_changed tells so, and a rebuild has none left", async () => {
  const root = await projectDir(named("first"));
  host = await createAppHost({ game: root, mode: "edit", editor: () => game });
  await host.create({ appId: "play", mode: "play" });
  const heard: Optional<number>[][] = [];
  host.connect("main", {
    notify: (text) =>
      void heard.push((JSON.parse(text) as HostAppsChanged).params.apps.map((a) => a.codeChanges)),
  });
  await writeFile(join(root, "game.js"), named("second"));
  await vi.waitFor(() => expect(heard).toEqual([[1, undefined, 1]]), 5000);

  await host.rebuild("main");
  expect(await gameOf("main")).toBe("second");
  expect([codeChanges("main"), codeChanges("play")]).toEqual([0, 1]);
  await writeFile(join(root, "game.js"), named("third"));
  await vi.waitFor(() => expect([codeChanges("main"), codeChanges("play")]).toEqual([1, 2]), 5000);

  // An App made later, from the code the rebuild read, has that change too.
  await host.create({ appId: "late", mode: "play" });
  expect(await gameOf("late")).toBe("second");
  await vi.waitFor(() => expect(codeChanges("late")).toBe(1), 5000);
});

test("host.rebuild_app takes an executor, which later rebuilds keep", async () => {
  const root = await projectDir();
  host = await createAppHost({ game: root, executor: "single", workers: 1 });
  const executors = [];
  for (const executor of [undefined, "parallel", undefined] as const) {
    executors.push(
      (await client("main").call("host.rebuild_app", { appId: "main", executor })).executor,
    );
  }
  expect(executors).toEqual(["single", "parallel", "parallel"]);
});

test("host.rebuild_app refuses the Editor App and an unknown one", async () => {
  host = await createAppHost({ game, editor: () => game });
  const rebuild = (appId: string) => client("main").call("host.rebuild_app", { appId });
  await expect(rebuild("editor")).rejects.toMatchObject({ kind: "icicle.bad_state" });
  await expect(rebuild("gone")).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    candidates: ["main", "editor"],
  });
});

/** A Game whose Apps start once the test lets each go, and count while they live. */
function slowGame() {
  const gates: (() => void)[] = [];
  const live = new Set<object>();
  const plugin = definePlugin({
    name: "game",
    async start(ctx) {
      live.add(ctx.world);
      await new Promise<void>((go) => gates.push(go));
    },
    dispose: (ctx) => void live.delete(ctx.world),
  });
  const starting = (n: number) => vi.waitFor(() => expect(gates).toHaveLength(n));
  return { plugin, gates, live, starting };
}

test("the first of two overlapping rebuilds wins; the other disposes its App and says the App changed", async () => {
  const { plugin, gates, live, starting } = slowGame();
  const opening = createAppHost({ game: plugin });
  await starting(1);
  gates[0]?.();
  host = await opening;
  const rebuilds = [host.rebuild("main"), host.rebuild("main")];
  await starting(3);
  // Both in one turn, so each is ready before either takes the old one's place.
  gates[1]?.();
  gates[2]?.();
  const [first, second] = await Promise.allSettled(rebuilds);
  expect([first?.status, second?.status].toSorted()).toEqual(["fulfilled", "rejected"]);
  expect(host.apps()).toMatchObject([{ appId: "main", generation: 1 }]);
  expect(host.apps()[0]?.lastError).toBeUndefined();
  expect(live.size).toBe(1);
});

test("what is written to an App while it rebuilds is in its new build", async () => {
  const { plugin, gates, starting } = slowGame();
  const opening = createAppHost({ game: plugin, mode: "edit" });
  await starting(1);
  gates[0]?.();
  host = await opening;
  const rebuilding = host.rebuild("main");
  await starting(2);
  await client("main").call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  gates[1]?.();
  await rebuilding;
  expect(await sceneIds("main")).toEqual(["lamp"]);
});

test("an App disposed while it rebuilds stays gone", async () => {
  const { plugin, gates, live, starting } = slowGame();
  const opening = createAppHost({ game: plugin });
  await starting(1);
  gates[0]?.();
  host = await opening;
  const rebuilding = host.rebuild("main");
  await starting(2);
  await host.dispose("main");
  gates[1]?.();
  await expect(rebuilding).rejects.toMatchObject({ kind: "icicle.method_failed" });
  expect(host.apps()).toEqual([]);
  expect(live.size).toBe(0);
});

test("close waits for the Apps still starting and leaves none behind", async () => {
  const { plugin, gates, live, starting } = slowGame();
  const opening = createAppHost({ game: plugin });
  await starting(1);
  gates[0]?.();
  host = await opening;
  const creating = host.create({ appId: "play", mode: "play" });
  await starting(2);
  let closed = false;
  const closing = host.close().then(() => {
    closed = true;
  });
  await new Promise((resolve) => setTimeout(resolve, 20));
  expect(closed).toBe(false);
  gates[1]?.();
  await expect(creating).rejects.toMatchObject({ kind: "icicle.bad_state" });
  await closing;
  expect(host.apps()).toEqual([]);
  expect(live.size).toBe(0);
  await expect(host.create({ appId: "late", mode: "play" })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
});

test("an App still starting when another Project opens does not join it", async () => {
  const { plugin, gates, live, starting } = slowGame();
  const opening = createAppHost({ game: plugin });
  await starting(1);
  gates[0]?.();
  host = await opening;
  await host.dispose("main");
  const creating = host.create({ appId: "main", mode: "play" });
  await starting(2);
  const opened = host.open(await projectDir());
  // Opens the Project once its files are read.
  await vi.waitFor(() => expect(host?.project).toBeDefined());
  gates[1]?.();
  await expect(creating).rejects.toMatchObject({ kind: "icicle.bad_state" });
  await opened;
  expect(host.apps()).toMatchObject([{ appId: "main", game: "game.js" }]);
  expect(live.size).toBe(0);
});

/** Lets the time limits of `work` pass until it is done. */
async function elapse(work: Promise<unknown>) {
  let done = false;
  const ended = () => {
    done = true;
  };
  work.then(ended, ended);
  while (!done) {
    vi.advanceTimersByTime(500);
    await new Promise((resolve) => setImmediate(resolve));
  }
}

test("an App whose start never returns holds up neither the opening of another Project nor close", async () => {
  vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
  onTestFinished(() => void vi.useRealTimers());
  const { plugin, gates, live } = slowGame();
  const opening = createAppHost({ game: plugin });
  await vi.waitFor(() => expect(gates).toHaveLength(1));
  gates[0]?.();
  host = await opening;
  await host.dispose("main");
  const stuck = host.create({ appId: "main", mode: "play" }).catch((e) => e.kind);
  await vi.waitFor(() => expect(gates).toHaveLength(2));
  const root = await projectDir();
  await elapse(host.open(root));
  expect(await stuck).toBe("icicle.bad_state");
  expect(host.apps()).toMatchObject([{ appId: "main", game: "game.js" }]);

  // It starts after all, and is dropped.
  gates[1]?.();
  await vi.waitFor(() => expect(live.size).toBe(0));
  expect(host.apps()).toMatchObject([{ appId: "main", game: "game.js" }]);

  await writeFile(
    join(root, "game.js"),
    'export default { name: "stuck", build() {}, start: () => new Promise(() => {}) };\n',
  );
  const rebuilding = host.rebuild("main").catch((e) => e.kind);
  await elapse(host.close());
  expect(await rebuilding).toBe("icicle.method_failed");
  expect(host.apps()).toEqual([]);
});
