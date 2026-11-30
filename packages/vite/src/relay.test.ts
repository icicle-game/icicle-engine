import {
  mkdir,
  mkdtemp,
  readdir,
  readFile,
  rename,
  rm,
  symlink,
  writeFile,
} from "node:fs/promises";
import { request } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import type { Optional } from "@icicle-engine/core";
import { createServer, type ViteDevServer } from "vite";
import { afterEach, beforeEach, expect, test } from "vitest";
import { type IcicleOptions, icicle } from "./index.ts";

let dir: string;
let root: string;
let server: Optional<ViteDevServer>;
let base: string;

beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-relay-"));
  root = join(dir, "project");
  await writeFile(join(dir, "outside.txt"), "keep");
  await mkdir(root);
  await serve();
});

async function serve(options?: IcicleOptions) {
  await server?.close();
  server = await createServer({
    root,
    configFile: false,
    logLevel: "silent",
    plugins: [icicle(options)],
    server: { host: "127.0.0.1", port: 0 },
  });
  await server.listen();
  base = server.resolvedUrls?.local[0]?.replace(/\/$/, "") as string;
}

afterEach(async () => {
  await server?.close();
  server = undefined;
  await rm(dir, { recursive: true, force: true });
});

interface Custom {
  type: string;
  event?: string;
  data?: Record<string, unknown>;
}

/** A page's end of the HMR channel, as the Page Bridge uses it. */
async function page() {
  const url = `${base.replace("http", "ws")}/?token=${server?.config.webSocketToken}`;
  const ws = new WebSocket(url, "vite-hmr");
  const inbox: Custom[] = [];
  const waiters: (() => void)[] = [];
  ws.onmessage = ({ data }) => {
    inbox.push(JSON.parse(String(data)));
    for (const w of waiters.splice(0)) w();
  };
  await new Promise((resolve) => ws.addEventListener("open", resolve, { once: true }));
  const send = (event: string, data: object) =>
    ws.send(JSON.stringify({ type: "custom", event, data }));
  /** The next custom event of that name. */
  const next = async (event: string): Promise<Record<string, unknown>> => {
    for (;;) {
      const i = inbox.findIndex((m) => m.type === "custom" && m.event === event);
      if (i >= 0) return inbox.splice(i, 1)[0]?.data as Record<string, unknown>;
      await new Promise<void>((resolve) => waiters.push(resolve));
    }
  };
  return { ws, send, next, inbox };
}

/**
 * Announces apps, and whether it hosts the Project, and answers every request with the appId it
 * was routed to (`host` for none), or `read-only:<appId>`.
 */
async function pageWithApps(apps: string[], host = false) {
  const p = await page();
  p.send("icicle:apps", { apps: apps.map((appId) => ({ appId, instance: appId })), host });
  await expect.poll(() => listedApps()).toEqual(expect.arrayContaining(apps));
  void (async () => {
    for (;;) {
      const { id, appId = "host", message, readOnly } = await p.next("icicle:rpc");
      const { id: rpcId } = JSON.parse(message as string);
      const result = readOnly ? `read-only:${appId}` : appId;
      p.send("icicle:rpc", {
        id,
        response: JSON.stringify({ jsonrpc: "2.0", id: rpcId, result }),
      });
    }
  })();
  return p;
}

async function listedApps(): Promise<string[]> {
  const apps = (await (await fetch(`${base}/__icicle/apps`)).json()) as { appId: string }[];
  return apps.map((a) => a.appId);
}

const rpc = (path: string, init: RequestInit = {}) =>
  fetch(`${base}${path}`, {
    method: "POST",
    body: JSON.stringify({ jsonrpc: "2.0", id: 7, method: "rpc.discover" }),
    ...init,
  });

test("the page is served with the headers cross-origin isolation needs", async () => {
  await writeFile(join(root, "index.html"), "<!doctype html>");
  const response = await fetch(`${base}/`);
  expect(response.ok).toBe(true);
  expect(response.headers.get("cross-origin-opener-policy")).toBe("same-origin");
  expect(response.headers.get("cross-origin-embedder-policy")).toBe("require-corp");
});

test("the Relay routes a request to the App named in the path, or else the latest one", async () => {
  await pageWithApps(["edit"]);
  await pageWithApps(["play"]);
  expect(await listedApps()).toEqual(["edit", "play"]);
  expect(await (await rpc("/__icicle/rpc/edit")).json()).toEqual({
    jsonrpc: "2.0",
    id: 7,
    result: "edit",
  });
  expect((await (await rpc("/__icicle/rpc")).json()).result).toBe("play");
});

/** The Project Manifest of a Project whose Game is `src/game.ts`. */
const manifest =
  'format = "icicle.project@2"\ngame = "icicle.script:src/game.ts"\nassets = "assets"\ncode = "src"\n';

test("with no App open, a request without appId goes to the page that hosts the Project", async () => {
  expect((await rpc("/__icicle/rpc")).status).toBe(404);
  await pageWithApps([], true);
  await expect.poll(async () => (await rpc("/__icicle/rpc")).status).toBe(200);
  expect((await (await rpc("/__icicle/rpc")).json()).result).toBe("host");
});

test("the dev server of a Project keeps its Endpoint File: the Relay's url and the Apps open to it, latest last, until it closes", async () => {
  await writeFile(join(root, "project.icicle"), manifest);
  await serve();
  const file = join(root, ".icicle", "endpoint.json");
  const endpoint = async () => JSON.parse(await readFile(file, "utf8").catch(() => "null"));
  const url = `${base}/__icicle/rpc`;
  await expect.poll(endpoint).toEqual({ format: "icicle.endpoint@1", url, apps: [] });
  await pageWithApps(["edit"]);
  const play = await pageWithApps(["play"]);
  await expect.poll(endpoint).toEqual({ format: "icicle.endpoint@1", url, apps: ["edit", "play"] });
  play.ws.close();
  await expect.poll(endpoint).toMatchObject({ apps: ["edit"] });
  await server?.close();
  server = undefined;
  expect(await endpoint()).toBe(null);
});

test("a dev server that closes leaves the Endpoint File another server of the Project has written since", async () => {
  await writeFile(join(root, "project.icicle"), manifest);
  const file = join(root, ".icicle", "endpoint.json");
  const url = async () => JSON.parse(await readFile(file, "utf8").catch(() => "{}")).url;
  await serve();
  await expect.poll(url).toBe(`${base}/__icicle/rpc`);
  const first = server as ViteDevServer;
  server = undefined;
  await serve();
  await expect.poll(url).toBe(`${base}/__icicle/rpc`);
  await first.close();
  expect(await url()).toBe(`${base}/__icicle/rpc`);
});

test("a change to code the Project's Game module imports reaches pages as icicle:game-changed instead of a reload", async () => {
  await mkdir(join(root, "src"));
  await writeFile(join(root, "src", "game.ts"), 'import { n } from "./n.ts";\nexport default n;\n');
  await writeFile(join(root, "src", "n.ts"), "export const n = 1;\n");
  await writeFile(join(root, "src", "other.ts"), "export const m = 1;\n");
  await writeFile(join(root, "project.icicle"), manifest);
  const p = await page();
  // Loading the Game, as an App Worker does, puts it and its imports in the module graph.
  expect((await fetch(`${base}/src/game.ts`)).ok).toBe(true);
  expect((await fetch(`${base}/src/other.ts`)).ok).toBe(true);
  await writeFile(join(root, "src", "n.ts"), "export const n = 2;\n");
  expect(await p.next("icicle:game-changed")).toEqual({ file: "src/n.ts" });
  // Nor does it reload the page; it hears besides that the files changed, as those of any Asset do.
  expect(
    p.inbox.filter((m) => m.type !== "connected" && m.event !== "icicle:files-changed"),
  ).toEqual([]);
});

test("the Game is followed by its Asset Id to where it was moved", async () => {
  await mkdir(join(root, "src", "main"), { recursive: true });
  await writeFile(
    join(root, "project.icicle"),
    manifest.replace("icicle.script:src/game.ts", "icicle.script:gaama1aaaa"),
  );
  await writeFile(join(root, "src/game.ts"), "export default 1;\n");
  await writeFile(join(root, "src/game.ts.uid"), 'id = "gaama1aaaa"\n');
  const p = await page();
  await rename(join(root, "src/game.ts.uid"), join(root, "src/main/game.ts.uid"));
  await rename(join(root, "src/game.ts"), join(root, "src/main/game.ts"));
  expect((await fetch(`${base}/src/main/game.ts`)).ok).toBe(true);
  // The watcher may start late: write until it tells.
  await expect
    .poll(async () => {
      await writeFile(join(root, "src/main/game.ts"), `export default ${Math.random()};\n`);
      return p.inbox.some((m) => m.event === "icicle:game-changed");
    })
    .toBe(true);
});

test("a page with the Game loaded is told of code that is moved or deleted, the Game too, and not reloaded", async () => {
  const uid = 'id = "gaama1aaaa"\n';
  const files = {
    "project.icicle": manifest.replace("icicle.script:src/game.ts", "icicle.script:gaama1aaaa"),
    "index.html": '<script type="module" src="/page.js"></script>',
    "page.js": "",
    "src/game.ts":
      'import { n } from "./n.ts";\nimport { m } from "./m.ts";\nexport default n + m;\n',
    "src/game.ts.uid": uid,
    "src/n.ts": "export const n = 1;\n",
    "src/m.ts": "export const m = 1;\n",
  };
  await mkdir(join(root, "src", "main"), { recursive: true });
  for (const [path, text] of Object.entries(files)) await writeFile(join(root, path), text);
  await serve();
  const p = await page();
  const load = (path: string) => fetch(`${base}/${path}`);
  for (const path of ["index.html", "page.js", "src/game.ts", "src/n.ts", "src/m.ts"])
    expect((await load(path)).ok).toBe(true);
  // The watcher may start late: write until it tells.
  await expect
    .poll(async () => {
      await writeFile(join(root, "src/n.ts"), `export const n = ${Math.random()};\n`);
      return p.inbox.some((m) => m.event === "icicle:game-changed");
    })
    .toBe(true);
  const told = async (change: () => Promise<unknown>) => {
    await new Promise((resolve) => setTimeout(resolve, 200));
    p.inbox.length = 0;
    await change();
    await expect
      .poll(() => p.inbox.map((m) => m.event ?? m.type), { timeout: 3000 })
      .toContain("icicle:game-changed");
    await new Promise((resolve) => setTimeout(resolve, 200));
    expect(p.inbox.map((m) => m.type)).not.toContain("full-reload");
  };
  await told(() => rm(join(root, "src/m.ts")));
  await told(async () => {
    const text = 'import { n } from "../n.ts";\nexport default n;\n';
    await writeFile(join(root, "src/game.ts"), text);
    await rename(join(root, "src/game.ts.uid"), join(root, "src/main/game.ts.uid"));
    await rename(join(root, "src/game.ts"), join(root, "src/main/game.ts"));
  });
  expect((await load("src/main/game.ts")).ok).toBe(true);
  await told(() => writeFile(join(root, "src/n.ts"), "export const n = 5;\n"));
});

test("an appId no page has announced gets -32001 with the known appIds", async () => {
  await pageWithApps(["main"]);
  const response = await rpc("/__icicle/rpc/mian");
  expect(response.status).toBe(404);
  expect(await response.json()).toMatchObject({
    jsonrpc: "2.0",
    id: null,
    error: { code: -32001, data: { kind: "icicle.unknown_name", candidates: ["main"] } },
  });
});

test("a page that disconnects takes its Apps out of the Relay", async () => {
  const p = await pageWithApps(["gone"]);
  p.ws.close();
  await expect.poll(() => listedApps()).toEqual([]);
});

test("requests from a non-local Origin or Host are refused", async () => {
  await pageWithApps(["main"]);
  expect((await rpc("/__icicle/rpc", { headers: { origin: "https://evil.example" } })).status).toBe(
    403,
  );
  expect(await statusWithHost("evil.example")).toBe(403);
  expect((await rpc("/__icicle/rpc", { headers: { origin: "http://localhost:5173" } })).ok).toBe(
    true,
  );
});

/** fetch cannot set Host, so this goes through node:http. */
function statusWithHost(host: string): Promise<Optional<number>> {
  return new Promise((resolve, reject) => {
    const req = request(`${base}/__icicle/rpc`, { method: "POST", headers: { host } }, (res) => {
      res.resume();
      resolve(res.statusCode);
    });
    req.on("error", reject);
    req.end("{}");
  });
}

async function write(path: string, text: string) {
  const p = await page();
  p.send("icicle:file", { id: 1, op: "write", path, base64: btoa(text) });
  return p.next("icicle:file");
}

test("a page writes files under the Project root through the Relay", async () => {
  expect(await write("assets/scenes/main.scene", "{}")).toEqual({ id: 1 });
  expect(await readFile(join(root, "assets/scenes/main.scene"), "utf8")).toBe("{}");
});

test("writes of one file at once through the Relay leave one of them whole, never a mix", async () => {
  const p = await page();
  const long = Buffer.alloc(4 << 20, "a");
  const short = Buffer.alloc(1 << 20, "b");
  for (let i = 0; i < 4; i++) {
    p.send("icicle:file", {
      id: 1,
      op: "write",
      path: "out/a.bin",
      base64: long.toString("base64"),
    });
    p.send("icicle:file", {
      id: 2,
      op: "write",
      path: "out/a.bin",
      base64: short.toString("base64"),
    });
    await Promise.all([p.next("icicle:file"), p.next("icicle:file")]);
    const file = await readFile(join(root, "out/a.bin"));
    expect(file.equals(long) || file.equals(short)).toBe(true);
  }
  expect(await list("out")).toEqual({ id: 2, paths: ["a.bin"] });
});

async function list(dir: string) {
  const p = await page();
  p.send("icicle:file", { id: 2, op: "list", path: dir });
  return p.next("icicle:file");
}

test("a page lists the files under a directory of the Project root through the Relay", async () => {
  await write("assets/scenes/main.scene", "{}");
  await write("assets/a.png", "");
  expect(await list("assets")).toEqual({ id: 2, paths: ["a.png", "scenes/main.scene"] });
  expect(await list("missing")).toEqual({ id: 2, paths: [] });
  await symlink(dir, join(root, "link"));
  for (const path of ["..", dir, "link"]) {
    expect(await list(path)).toEqual({
      id: 2,
      error: expect.stringContaining("outside the Project root"),
    });
  }
});

test("a page reads code and pages as their files are, not as the dev server runs them", async () => {
  const text = "export const n: number = 1; // kept\n";
  await write("src/a.ts", text);
  await write("index.html", "<p>as it is</p>");
  expect(await (await fetch(`${base}/src/a.ts`)).text()).not.toBe(text);
  const read = await fetch(`${base}/src/a.ts?icicle-file`);
  expect(await read.text()).toBe(text);
  expect(read.headers.get("content-type")).toBe("application/octet-stream");
  expect(await (await fetch(`${base}/index.html?icicle-file`)).text()).toBe("<p>as it is</p>");
  await write("src/50% \u00e9.ts", text);
  expect(await (await fetch(`${base}/src/50%25%20%C3%A9.ts?icicle-file`)).text()).toBe(text);
  expect((await fetch(`${base}/src/none.ts?icicle-file`)).status).toBe(404);
  await writeFile(join(dir, "outside.ts"), "keep");
  await symlink(dir, join(root, "link"));
  for (const path of ["link/outside.ts", "..%2Foutside.ts", "%2E%2E/outside.ts"]) {
    const { status } = await fetch(`${base}/${path}?icicle-file`);
    expect([path, status]).toEqual([path, 404]);
  }
});

test("a page gets the Asset Ids of the files in the Project's directories through the Relay, and whether it may only read", async () => {
  await write(
    "project.icicle",
    'format = "icicle.project@2"\ngame = "icicle.script:gaaa1aaaaa"\nassets = "assets"\ncode = "src"\n',
  );
  await write("assets/a.scene", 'id = "aaaa1aaaaa"\n');
  await write("assets/m/hero.glb.import", 'id = "hera1aaaaa"\n');
  await write("src/g.ts.uid", 'id = "gaaa1aaaaa"\n');
  await write("assets/b.note", 'id = "nate1aaaaa"\n');
  await write("other.scene", 'id = "bbbb1aaaaa"\n');
  const ask = async (...authored: string[]) => {
    const p = await page();
    p.send("icicle:file", { id: 5, op: "ids", authored });
    return p.next("icicle:file");
  };
  const ids = [
    ["assets/a.scene", "aaaa1aaaaa"],
    ["assets/m/hero.glb", "hera1aaaaa"],
    ["src/g.ts", "gaaa1aaaaa"],
  ];
  expect(await ask(".scene")).toEqual({ id: 5, ids });
  const [scene, ...others] = ids;
  expect(await ask(".note", ".scene")).toEqual({
    id: 5,
    ids: [scene, ["assets/b.note", "nate1aaaaa"], ...others],
  });
  await serve({ readOnly: true });
  expect(await ask(".scene")).toEqual({ id: 5, ids, readOnly: true });
});

async function move(from: string, to: string) {
  const p = await page();
  p.send("icicle:file", { id: 3, op: "move", path: from, to });
  return p.next("icicle:file");
}

test("a page moves a file under the Project root through the Relay, which removes the directories it leaves empty", async () => {
  await write("assets/models/kit/a.png", "a");
  await write("assets/models/b.png", "b");
  expect(await move("assets/models/kit/a.png", "assets/chars/a.png")).toEqual({ id: 3 });
  expect(await readFile(join(root, "assets/chars/a.png"), "utf8")).toBe("a");
  expect(await list("assets")).toEqual({ id: 2, paths: ["chars/a.png", "models/b.png"] });
  expect(await move("assets/models/b.png", "assets/chars/a.png")).toEqual({
    id: 3,
    error: '"assets/chars/a.png" already exists.',
  });
  expect(await move("assets/models/b.png", "assets/b.png")).toEqual({ id: 3 });
  expect(await readdir(join(root, "assets"))).toEqual(["b.png", "chars"]);
});

test("a move from or to outside the Project root is refused and moves nothing", async () => {
  await write("a.txt", "a");
  await symlink(dir, join(root, "link"));
  for (const [from, to] of [
    ["a.txt", "../moved.txt"],
    ["a.txt", "link/moved.txt"],
    ["../outside.txt", "b.txt"],
    ["link/outside.txt", "b.txt"],
  ]) {
    expect(await move(from as string, to as string)).toEqual({
      id: 3,
      error: expect.stringContaining("outside the Project root"),
    });
  }
  expect(await readFile(join(root, "a.txt"), "utf8")).toBe("a");
  expect(await readFile(join(dir, "outside.txt"), "utf8")).toBe("keep");
});

async function remove(path: string) {
  const p = await page();
  p.send("icicle:file", { id: 4, op: "remove", path });
  return p.next("icicle:file");
}

test("a page deletes a file under the Project root through the Relay, which removes the directories it leaves empty", async () => {
  await write("assets/models/kit/a.png", "a");
  await write("assets/models/b.png", "b");
  expect(await remove("assets/models/kit/a.png")).toEqual({ id: 4 });
  expect(await list("assets")).toEqual({ id: 2, paths: ["models/b.png"] });
  expect(await readdir(join(root, "assets/models"))).toEqual(["b.png"]);
  expect(await remove("assets/models/b.png")).toEqual({ id: 4 });
  expect(await readdir(root)).not.toContain("assets");
  expect(await remove("assets/models/b.png")).toEqual({
    id: 4,
    error: 'No file "assets/models/b.png".',
    name: "NotFoundError",
  });
  expect(await move("assets/models/b.png", "assets/c.png")).toEqual({
    id: 3,
    error: 'No file "assets/models/b.png".',
    name: "NotFoundError",
  });
});

test("deleting or moving away the last file in one of the Project's directories keeps the directory", async () => {
  await writeFile(
    join(root, "project.icicle"),
    'format = "icicle.project@2"\ngame = "icicle.script:src/game.ts"\nassets = "content/assets"\ncode = "src"\n',
  );
  await write("content/assets/models/a.png", "a");
  await write("content/assets/models/b.png", "b");
  expect(await remove("content/assets/models/a.png")).toEqual({ id: 4 });
  expect(await move("content/assets/models/b.png", "b.png")).toEqual({ id: 3 });
  expect(await readdir(join(root, "content", "assets"))).toEqual([]);
  await write("src/a.ts", "a");
  expect(await remove("src/a.ts")).toEqual({ id: 4 });
  expect(await readdir(join(root, "src"))).toEqual([]);
});

test("a delete outside the Project root is refused and deletes nothing", async () => {
  await symlink(dir, join(root, "link"));
  for (const path of ["../outside.txt", join(dir, "outside.txt"), "link/outside.txt"]) {
    expect(await remove(path)).toEqual({
      id: 4,
      error: expect.stringContaining("outside the Project root"),
    });
  }
  expect(await readFile(join(dir, "outside.txt"), "utf8")).toBe("keep");
});

test("a write that would leave the Project root is refused and writes nothing", async () => {
  await symlink(dir, join(root, "link"));
  for (const path of ["../outside.txt", join(dir, "outside.txt"), "link/outside.txt"]) {
    expect(await write(path, "lost")).toEqual({
      id: 1,
      error: expect.stringContaining("outside the Project root"),
    });
  }
  expect(await readFile(join(dir, "outside.txt"), "utf8")).toBe("keep");
});

test("a read-only Relay asks the page for a read-only connection to the App", async () => {
  await serve({ readOnly: true });
  await pageWithApps(["main"]);
  expect((await (await rpc("/__icicle/rpc/main")).json()).result).toBe("read-only:main");
});

test("a request the App does not answer in time fails with icicle.timeout", async () => {
  await serve({ timeout: 50 });
  const p = await page();
  p.send("icicle:apps", { apps: [{ appId: "stuck", instance: "stuck" }] });
  await expect.poll(() => listedApps()).toEqual(["stuck"]);
  const response = await rpc("/__icicle/rpc/stuck");
  expect(response.status).toBe(504);
  expect(await response.json()).toMatchObject({
    jsonrpc: "2.0",
    id: null,
    error: { code: -32010, data: { kind: "icicle.timeout" } },
  });
});

test("files changing in the Project's directories reach pages as one icicle:files-changed, relative to the Project root; others do not", async () => {
  await writeFile(
    join(root, "project.icicle"),
    'format = "icicle.project@2"\ngame = "icicle.script:src/game.ts"\nassets = "assets"\ncode = "src"\n',
  );
  await mkdir(join(root, "assets", "tex"), { recursive: true });
  await mkdir(join(root, "src"));
  await mkdir(join(root, ".icicle"), { recursive: true });
  await serve();
  const p = await page();
  // The watcher may start after the server listens: write until it tells.
  await expect
    .poll(async () => {
      await writeFile(join(root, "assets", "ready.txt"), String(Math.random()));
      return p.inbox.some((m) => m.event === "icicle:files-changed");
    })
    .toBe(true);
  await new Promise((resolve) => setTimeout(resolve, 200));
  p.inbox.length = 0;

  await writeFile(join(root, ".icicle", "cache.bin"), "x");
  await writeFile(join(root, "other.txt"), "x");
  await writeFile(join(root, "assets", "tex", "a.png"), "x");
  await writeFile(join(root, "assets", "b.png"), "x");
  await writeFile(join(root, "src", "c.wesl"), "x");
  expect((await p.next("icicle:files-changed")).paths).toEqual(
    expect.arrayContaining(["assets/tex/a.png", "assets/b.png", "src/c.wesl"]),
  );
  await rm(join(root, "assets", "b.png"));
  expect(await p.next("icicle:files-changed")).toEqual({ paths: ["assets/b.png"] });
  // A write through the Relay goes by a temporary file, which no page hears of.
  p.send("icicle:file", { id: 1, op: "write", path: "assets/c.txt", base64: btoa("c") });
  expect(await p.next("icicle:files-changed")).toEqual({ paths: ["assets/c.txt"] });
  await new Promise((resolve) => setTimeout(resolve, 200));
  expect(p.inbox.filter((m) => m.event === "icicle:files-changed")).toEqual([]);
});

test("the Project's code fails to load, naming its tsconfig.json, when that extends a file that is not there", async () => {
  await writeFile(
    join(root, "tsconfig.json"),
    '{\n  // shared\n  "extends": "./missing/base",\n}\n',
  );
  await mkdir(join(root, "src"));
  await writeFile(join(root, "src", "game.ts"), "export const a: number = 1;\n");
  await expect(server?.transformRequest("/src/game.ts")).rejects.toThrow(
    /tsconfig\.json extends "\.\/missing\/base", which does not exist/,
  );
  await writeFile(join(root, "missing.json"), "{}");
  await writeFile(join(root, "tsconfig.json"), '{ "extends": ["./missing"] }\n');
  await expect(server?.transformRequest("/src/game.ts")).resolves.toBeTruthy();
});
