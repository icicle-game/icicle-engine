import { mkdir, mkdtemp, readFile, rm, symlink, writeFile } from "node:fs/promises";
import { request } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createServer, type ViteDevServer } from "vite";
import { afterEach, beforeEach, expect, test } from "vitest";
import { type IcicleOptions, icicle } from "./index.ts";

let dir: string;
let root: string;
let server: ViteDevServer | undefined;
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
  return { ws, send, next };
}

/** Announces apps and answers every request with the appId it was routed to, or `read-only:<appId>`. */
async function pageWithApps(apps: string[]) {
  const p = await page();
  p.send("icicle:apps", { apps });
  await expect.poll(() => listedApps()).toEqual(expect.arrayContaining(apps));
  void (async () => {
    for (;;) {
      const { id, appId, message, readOnly } = await p.next("icicle:rpc");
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
function statusWithHost(host: string): Promise<number | undefined> {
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
  p.send("icicle:write", { id: 1, path, base64: btoa(text) });
  return p.next("icicle:write");
}

test("a page writes files under the Project root through the Relay", async () => {
  expect(await write("assets/scenes/main.scene.json", "{}")).toEqual({ id: 1 });
  expect(await readFile(join(root, "assets/scenes/main.scene.json"), "utf8")).toBe("{}");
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
  p.send("icicle:apps", { apps: ["stuck"] });
  await expect.poll(() => listedApps()).toEqual(["stuck"]);
  const response = await rpc("/__icicle/rpc/stuck");
  expect(response.status).toBe(504);
  expect(await response.json()).toMatchObject({
    jsonrpc: "2.0",
    id: null,
    error: { code: -32010, data: { kind: "icicle.timeout" } },
  });
});
