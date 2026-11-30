import type { HostApp, Optional } from "@icicle-engine/core/protocol-client";
import { afterAll, beforeAll, expect, test } from "vitest";
import { commands } from "vitest/browser";

// The Project's page opens it and creates the Edit App "edit"; the agent here works only through
// the Relay's HTTP endpoint, as one outside the browser would.
let base: string;
beforeAll(async () => {
  base = await commands.openRelayPage(["edit"], {}, "relay-project");
});
afterAll(async () => {
  await commands.relayWriteFile("relay-project", "src/version.ts", "export const version = 1;\n");
  // Closed first: until then the dev server may rewrite the Project's Endpoint File in .icicle.
  await commands.closeRelayPage("relay-project");
  await commands.relayWriteFile("relay-project", ".icicle", null);
  await commands.relayWriteFile("relay-project", "assets/notes", null);
  await commands.relayWriteFile("relay-project", "src/code", null);
  await commands.relayWriteFile("relay-project", "assets/watched.png", null);
  await commands.relayWriteFile("relay-project", "assets/watched.png.import", null);
});

// Rebuilds and loads that take 4–8 s beside the other browser test files take over 10 s on a
// loaded machine, hence the 30 s waits.
let id = 0;
/** Calls `method` at `/__icicle/rpc/<appId>`, or at `/__icicle/rpc` without one; resolves to its result. */
// biome-ignore lint/suspicious/noExplicitAny: each test knows the result it asked for.
async function call(appId: Optional<string>, method: string, params?: object): Promise<any> {
  const path = appId === undefined ? "/__icicle/rpc" : `/__icicle/rpc/${appId}`;
  const { body } = await commands.relayCall(`${base}${path}`, {
    jsonrpc: "2.0",
    id: ++id,
    method,
    params,
  });
  if (body.error) throw Object.assign(new Error(JSON.stringify(body.error)), body.error.data);
  return body.result;
}

const edit = async (): Promise<HostApp> =>
  ((await call("edit", "host.apps")) as HostApp[]).find((a) => a.appId === "edit") as HostApp;
const hash = async () => (await call("edit", "world.hash")).hash as string;

test("the page creates its Edit App from the Project Manifest's Game and start Scene", async () => {
  expect(await call(undefined, "host.project")).toMatchObject({
    gamePath: "src/game-project.ts",
  });
  expect(await edit()).toMatchObject({
    mode: "edit",
    game: "src/game-project.ts",
    status: "running",
  });
  expect(await call("edit", "world.query", { with: ["icicle.SceneId"] })).toMatchObject({
    entities: [expect.anything()],
  });
});

test("an agent creates a Play App, steps it and disposes it, and the Edit App's World Hash stays the same", async () => {
  const before = await hash();
  expect(
    await call(undefined, "host.create_app", {
      appId: "play",
      mode: "play",
      scene: "assets/scenes/main.scene",
      paused: true,
    }),
  ).toMatchObject({ appId: "play", mode: "play", generation: 0, status: "paused" });
  expect(await call("play", "app.step", { frames: 3 })).toMatchObject({ frame: 3 });
  expect(await call("play", "world.hash")).toMatchObject({ frame: 3 });
  expect(await call("edit", "host.dispose_app", { appId: "play" })).toBe(null);
  expect(((await call("edit", "host.apps")) as HostApp[]).map((a) => a.appId)).toEqual(["edit"]);
  expect(await hash()).toBe(before);
});

test("the Play flow: scene.save to a Project path, then host.create_app on that file", async () => {
  const path = ".icicle/editor/play.scene";
  await call("edit", "world.spawn_entity", { sceneId: "added", components: {} });
  expect(await call("edit", "scene.save", { path })).toEqual({ path, uncovered: [] });
  await call(undefined, "host.create_app", {
    appId: "run",
    mode: "play",
    scene: path,
    paused: true,
  });
  expect((await call("run", "world.hash")).hash).toBe(await hash());
  await call(undefined, "host.dispose_app", { appId: "run" });
});

test("an App the Host creates lists the files of the Project's directories and writes to them", async () => {
  expect(await call("edit", "asset.list")).toEqual({
    files: [
      { path: "assets/scenes/main.scene", id: expect.any(String), kind: "icicle.scene" },
      { path: "src/game-project.ts", id: expect.any(String), kind: "icicle.script" },
      { path: "src/game-project.ts.uid" },
      { path: "src/version.ts", id: expect.any(String), kind: "icicle.script" },
      { path: "src/version.ts.uid" },
    ],
  });
  await call("edit", "asset.write", { path: "assets/notes/a.json", json: { n: 1 } });
  expect(await call("edit", "asset.list", { prefix: "assets/notes/" })).toEqual({
    files: [{ path: "assets/notes/a.json" }],
  });
  const written = await fetch(`${base}/assets/notes/a.json`);
  expect(await written.json()).toEqual({ n: 1 });
});

test("asset.move in an App the Host creates moves a file on disk through the dev server", async () => {
  await call("edit", "asset.write", { path: "assets/notes/b.json", json: { n: 2 } });
  expect(
    await call("edit", "asset.move", {
      from: "assets/notes/b.json",
      to: "assets/notes/moved/c.json",
    }),
  ).toEqual({
    moved: [{ from: "assets/notes/b.json", to: "assets/notes/moved/c.json" }],
    rewritten: [],
    project: false,
    mentions: [],
  });
  expect((await call("edit", "asset.list", { prefix: "assets/notes/" })).files).toEqual([
    { path: "assets/notes/a.json" },
    { path: "assets/notes/moved/c.json" },
  ]);
  expect(await (await fetch(`${base}/assets/notes/moved/c.json`)).json()).toEqual({ n: 2 });
});

test("asset.move and asset.copy in an App the Host creates keep code as it is written", async () => {
  const importing = 'import { a } from "./a.ts"; // kept\nexport const b: number = a;\n';
  const text = "export const a: number = 1;\n";
  await call("edit", "asset.write", { path: "src/code/a.ts", text });
  await call("edit", "asset.write", { path: "src/code/b.ts", text: importing });
  await call("edit", "asset.move", { from: "src/code/a.ts", to: "src/code/in/a.ts" });
  await call("edit", "asset.copy", { from: "src/code/b.ts", to: "src/code/in/b.ts" });
  const read = async (path: string) => (await fetch(`${base}/${path}?icicle-file`)).text();
  expect(await read("src/code/in/a.ts")).toBe(text);
  expect(await read("src/code/b.ts")).toBe(importing.replace("./a.ts", "./in/a.ts"));
  expect(await read("src/code/in/b.ts")).toBe(importing);
});

test("asset.delete in an App the Host creates deletes a file on disk through the dev server", async () => {
  await call("edit", "asset.write", { path: "assets/notes/d.json", json: { n: 3 } });
  expect(await call("edit", "asset.delete", { path: "assets/notes/d.json" })).toEqual({
    deleted: ["assets/notes/d.json"],
    broken: [],
    mentions: [],
    reloaded: [],
  });
  expect((await call("edit", "asset.list", { prefix: "assets/notes/" })).files).not.toContainEqual({
    path: "assets/notes/d.json",
  });
});

test("a change to the Game's code rebuilds the Edit App: generation +1, new code, same World Hash", async () => {
  const before = await hash();
  const { generation } = await edit();
  await commands.relayWriteFile("relay-project", "src/version.ts", "export const version = 2;\n");
  await expect
    .poll(async () => (await edit()).generation, { timeout: 30_000 })
    .toBe(generation + 1);
  expect(await call("edit", "fixture.version")).toBe(2);
  expect(await hash()).toBe(before);
});

test("when the changed Game throws, the old App keeps running and lastError says why", async () => {
  const { generation } = await edit();
  await commands.relayWriteFile(
    "relay-project",
    "src/version.ts",
    'export const version = 0;\nthrow new Error("broken build");\n',
  );
  await expect
    .poll(async () => (await edit()).lastError, { timeout: 30_000 })
    .toMatch(/broken build/);
  // Where it was thrown: the Game's own file is fine, the module it imports is not.
  expect((await edit()).lastError).toMatch(/version\.ts[^:\s]*:2:\d+/);
  expect(await edit()).toMatchObject({ generation, status: "running" });
  expect(await call("edit", "fixture.version")).toBe(2);

  await commands.relayWriteFile("relay-project", "src/version.ts", "export const version = 3;\n");
  await expect
    .poll(async () => (await edit()).generation, { timeout: 30_000 })
    .toBe(generation + 1);
  expect(await edit()).not.toHaveProperty("lastError");
  expect(await call("edit", "fixture.version")).toBe(3);
});

test("host.rebuild_app on an Edit App holding a Camera carries the Camera over with every field", async () => {
  const camera = { path: "icicle.2d", clearColor: [0.1, 0.2, 0.3, 1], viewport: [0, 0, 0.5, 1] };
  await call("edit", "world.spawn_entity", {
    sceneId: "camera",
    components: { "icicle.Camera": camera, "icicle.Projection": { kind: "orthographic" } },
  });
  const before = await hash();
  const { generation } = await edit();
  expect(await call(undefined, "host.rebuild_app", { appId: "edit" })).toMatchObject({
    generation: generation + 1,
  });
  expect(await edit()).not.toHaveProperty("lastError");
  expect(await hash()).toBe(before);
  expect(await call("edit", "world.get_components", { entity: "camera" })).toMatchObject({
    components: { "icicle.Camera": camera, "icicle.Projection": { kind: "orthographic" } },
  });
});

/** A PNG of `size` × `size` pixels, base64. */
async function png(size: number): Promise<string> {
  const canvas = new OffscreenCanvas(size, size);
  (canvas.getContext("2d") as OffscreenCanvasRenderingContext2D).fillRect(0, 0, size, size);
  const blob = await canvas.convertToBlob({ type: "image/png" });
  return btoa(String.fromCharCode(...new Uint8Array(await blob.arrayBuffer())));
}

test("a PNG rewritten outside the page reloads the texture an App loaded from it", async () => {
  const ref = "icicle.texture:assets/watched.png";
  await commands.relayWriteFile("relay-project", "assets/watched.png", await png(1), "base64");
  // Once the App has heard of the new file, a load reads it and no later report reloads it.
  await expect
    .poll(async () => (await call("edit", "asset.file_changes")).paths, { timeout: 30_000 })
    .toContain("assets/watched.png");
  await call("edit", "asset.load", { ref });
  await expect
    .poll(async () => (await call("edit", "asset.info", { ref })).state, { timeout: 30_000 })
    .toBe("ready");
  // The Edit App gives the new file its Asset Id once it has been still for a while.
  await expect
    .poll(async () => (await call("edit", "asset.resolve", { ref })).id, { timeout: 30_000 })
    .toEqual(expect.any(String));
  const { ref: known } = await call("edit", "asset.resolve", { ref });
  const { cursor } = await call("edit", "asset.changes");

  await commands.relayWriteFile("relay-project", "assets/watched.png", await png(2), "base64");
  await expect
    .poll(async () => (await call("edit", "asset.changes", { since: cursor })).events, {
      timeout: 30_000,
    })
    .toEqual([expect.objectContaining({ ref: known, event: "reloaded" })]);
});
