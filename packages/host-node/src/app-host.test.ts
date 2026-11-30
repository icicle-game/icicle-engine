import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
  createHostInputQueue,
  createInspectionClient,
  defineMethod,
  definePlugin,
  defineSystem,
  type Host,
  type Optional,
  type PresentationTarget,
  schema,
  Update,
} from "@icicle-engine/core";
import { afterEach, expect, onTestFinished, test } from "vitest";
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
  const before = reads;
  expect(before).toBeGreaterThan(1);

  ended.abort();
  await other.call("app.step");
  expect(reads).toBe(before);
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
async function projectDir(): Promise<string> {
  const root = await directory();
  await writeFile(join(root, "game.js"), 'export default { name: "game", build() {} };\n');
  await writeFile(
    join(root, "project.iproject"),
    'format = "icicle.project@2"\ngame = "game.js"\nassets = "assets"\n',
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
  expect(await main.call("host.project")).toMatchObject({ game: "game.js" });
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

test("host.import_files copies files into a folder of the Project's asset root, numbering a repeated name, and lists what it could not copy", async () => {
  const root = await directory();
  await writeFile(join(root, "game.js"), 'export default { name: "game", build() {} };\n');
  await writeFile(
    join(root, "project.iproject"),
    'format = "icicle.project@2"\ngame = "game.js"\nassets = "assets"\n',
  );
  const outside = await directory();
  const crate = join(outside, "crate.png");
  await writeFile(crate, "crate");
  const missing = join(outside, "gone.png");
  host = await createAppHost({ game: root });
  const client = createInspectionClient(host.connect("main"));

  const result = await client.call("host.import_files", {
    paths: [crate, crate, missing, "crate.png"],
    folder: "textures/props",
  });
  expect(result).toEqual({
    imported: [
      { source: crate, path: "textures/props/crate.png" },
      { source: crate, path: "textures/props/crate-2.png" },
    ],
    failed: [
      { source: missing, error: expect.stringContaining("gone.png") },
      { source: "crate.png", error: expect.stringContaining("absolute") },
    ],
  });
  expect(await readFile(join(root, "assets/textures/props/crate-2.png"), "utf8")).toBe("crate");
  expect((await client.call("host.import_files", { paths: [crate], folder: "" })).imported).toEqual(
    [{ source: crate, path: "crate.png" }],
  );
  for (const folder of ["../elsewhere", "/abs"]) {
    await expect(
      client.call("host.import_files", { paths: [crate], folder }),
    ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "folder" });
  }
});

test("host.reveal shows a Project path in the system's file manager, and host.pick_files gives what the user picks; a Host without system files has neither", async () => {
  const root = await directory();
  await writeFile(join(root, "game.js"), 'export default { name: "game", build() {} };\n');
  await writeFile(
    join(root, "project.iproject"),
    'format = "icicle.project@2"\ngame = "game.js"\nassets = "assets"\n',
  );
  await mkdir(join(root, "assets"));
  await writeFile(join(root, "assets/crate.png"), "crate");
  const shown: [string, boolean][] = [];
  const picked: unknown[] = [];
  host = await createAppHost({
    game: root,
    systemFiles: {
      reveal: async (path, directory) => void shown.push([path, directory]),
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
      folder: "",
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
