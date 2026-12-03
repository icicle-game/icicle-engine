import { mkdtemp, writeFile } from "node:fs/promises";
import { createServer, type RequestListener } from "node:http";
import type { AddressInfo } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createInspectionClient, definePlugin } from "@icicle-engine/core";
import { expect, onTestFinished, test } from "vitest";
import { connectHttp } from "./endpoint.ts";
import { serve } from "./serve.ts";

const emptyGame = definePlugin({ name: "empty", build() {} });

async function startServer(handler: RequestListener, path = "/__icicle/rpc"): Promise<string> {
  const server = createServer(handler);
  await new Promise<void>((listening) => server.listen(0, "127.0.0.1", listening));
  onTestFinished(() => {
    server.closeAllConnections();
    server.close();
  });
  return `http://127.0.0.1:${(server.address() as AddressInfo).port}${path}`;
}

/**
 * A minimal Relay double whose open Apps are `apps` (latest last), with optional per-appId
 * Instance Ids and a callback invoked as each request reaches the App.
 */
async function fakeRelay(
  apps: string[],
  instances = new Map<string, string>(),
  reached: (method: string) => void = () => {},
): Promise<string> {
  return startServer(async (req, res) => {
    const path = req.url ?? "";
    if (path === "/__icicle/apps") {
      res.end(JSON.stringify(apps.map((appId) => ({ appId }))));
      return;
    }
    let body = "";
    for await (const chunk of req) body += chunk;
    const appId = /^\/__icicle\/rpc(?:\/(.+))?$/.exec(path)?.[1] ?? apps.at(-1);
    if (appId === undefined || !apps.includes(appId)) {
      res.statusCode = 404;
      res.end(
        JSON.stringify({
          jsonrpc: "2.0",
          id: null,
          error: {
            code: -32001,
            message: `No App "${appId}".`,
            data: { kind: "icicle.unknown_name", candidates: [...apps] },
          },
        }),
      );
      return;
    }
    const methods = [
      { name: "app.info", "x-icicle-effect": "read" },
      { name: "world.stats", "x-icicle-effect": "read" },
    ];
    const answer = ({ id, method }: { id: unknown; method: string }) => {
      reached(method);
      const instance = instances.get(appId);
      const result =
        method === "rpc.discover" ? { methods } : { appId, ...(instance && { instance }) };
      return { jsonrpc: "2.0", id, result };
    };
    const message = JSON.parse(body);
    res.end(JSON.stringify(Array.isArray(message) ? message.map(answer) : answer(message)));
  });
}

async function projectDir(): Promise<string> {
  const root = await mkdtemp(join(tmpdir(), "icicle-connect-http-"));
  await writeFile(join(root, "game.js"), 'export default { name: "game", build() {} };\n');
  await writeFile(
    join(root, "project.icicle"),
    'format = "icicle.project@2"\ngame = "icicle.script:game.js"\nassets = "assets"\ncode = "src"\n',
  );
  return root;
}

test("connectHttp sends JSON-RPC requests over HTTP POST to a served App", async () => {
  const serving = await serve({ game: emptyGame, http: { port: 0 } });
  onTestFinished(() => serving.close());
  const client = createInspectionClient(connectHttp(serving.url as string));
  expect(await client.call("app.info")).toMatchObject({ mode: "play", paused: true });
});

test.each([
  [404, -32001, "icicle.unknown_name", 'No App "missing".', ["edit", "play"]],
  [502, -32010, "icicle.disconnected", "The App closed the connection.", []],
  [504, -32010, "icicle.timeout", "The App did not answer in time.", []],
] as const)(
  "connectHttp passes Relay HTTP %i JSON-RPC error (%s) through intact",
  async (status, code, kind, message, candidates) => {
    const url = await startServer((_req, res) => {
      res.statusCode = status;
      res.setHeader("Content-Type", "application/json");
      res.end(
        JSON.stringify({
          jsonrpc: "2.0",
          id: null,
          error: { code, message, data: { kind, candidates } },
        }),
      );
    });
    const client = createInspectionClient(connectHttp(url));
    await expect(client.call("app.info")).rejects.toMatchObject({
      kind,
      code,
      message,
      candidates,
    });
  },
);

test("connectHttp fails with icicle.disconnected when the endpoint is unreachable, drops the socket, or returns non-JSON-RPC", async () => {
  const unreachable = createInspectionClient(connectHttp("http://127.0.0.1:1/__icicle/rpc"));
  await expect(unreachable.call("app.info")).rejects.toMatchObject({
    kind: "icicle.disconnected",
    message: expect.stringContaining("http://127.0.0.1:1/__icicle/rpc"),
  });

  const dropUrl = await startServer((req) => void req.socket.destroy(), "/drop");
  await expect(createInspectionClient(connectHttp(dropUrl)).call("app.info")).rejects.toMatchObject(
    { kind: "icicle.disconnected", message: expect.stringContaining(dropUrl) },
  );

  const htmlUrl = await startServer((_req, res) => void res.end("<!doctype html>"), "/");
  await expect(createInspectionClient(connectHttp(htmlUrl)).call("app.info")).rejects.toMatchObject(
    { kind: "icicle.disconnected", message: expect.stringContaining(htmlUrl) },
  );
});

test("connectHttp resolves auto and auto/<appId> on every call so a restarted server is found", async () => {
  const root = await projectDir();
  const autoClient = createInspectionClient(connectHttp("auto", { project: root }));
  await expect(autoClient.call("app.info")).rejects.toMatchObject({ kind: "icicle.disconnected" });

  const first = await serve({ game: root, http: { port: 0 } });
  const firstInfo = await autoClient.call("app.info");
  await first.close();

  const second = await serve({ game: root, http: { port: 0 } });
  onTestFinished(() => second.close());
  const secondInfo = await autoClient.call("app.info");
  expect(secondInfo.instance).not.toBe(firstInfo.instance);

  const namedClient = createInspectionClient(connectHttp("auto/main", { project: root }));
  expect(await namedClient.call("app.info")).toMatchObject({ instance: secondInfo.instance });
});

test("connectHttp with pin keeps to the first reached App and fails with icicle.disconnected when it is gone", async () => {
  const apps = ["edit"];
  const url = await fakeRelay(apps);
  const client = createInspectionClient(connectHttp(url, { pin: true }));
  expect(await client.call("app.info")).toEqual({ appId: "edit" });

  apps.push("play");
  expect(await client.call("app.info")).toEqual({ appId: "edit" });

  apps.splice(0, 1);
  await expect(client.call("app.info")).rejects.toMatchObject({
    kind: "icicle.disconnected",
    message: expect.stringContaining('"edit"'),
  });
});

test("connectHttp with pin fails with icicle.disconnected when the pinned App is rebuilt before or during a call", async () => {
  const instances = new Map([["edit", "first"]]);
  const url = await fakeRelay(["edit"], instances);
  const client = createInspectionClient(connectHttp(url, { pin: true }));
  expect(await client.call("app.info")).toEqual({ appId: "edit", instance: "first" });

  instances.set("edit", "second");
  await expect(client.call("app.info")).rejects.toMatchObject({
    kind: "icicle.disconnected",
    message: expect.stringContaining('"edit"'),
  });

  // Rebuild landing right as the call reaches the App (after any pre-check would have run).
  const racedInstances = new Map([["edit", "first"]]);
  const racedUrl = await fakeRelay(["edit"], racedInstances, (method) => {
    if (method === "world.stats") racedInstances.set("edit", "second");
  });
  const raced = createInspectionClient(connectHttp(racedUrl, { pin: true }));
  expect(await raced.call("app.info")).toEqual({ appId: "edit", instance: "first" });
  await expect(raced.call("world.stats")).rejects.toMatchObject({
    kind: "icicle.disconnected",
    message: expect.stringContaining('"edit"'),
  });
});

test("connectHttp with pin fails with icicle.disconnected when no App is open, and does not re-pin an explicit appId url", async () => {
  const emptyRelay = await fakeRelay([]);
  await expect(
    createInspectionClient(connectHttp(emptyRelay, { pin: true })).call("app.info"),
  ).rejects.toMatchObject({ kind: "icicle.disconnected" });

  const instances = new Map([["edit", "first"]]);
  const explicitUrl = `${await fakeRelay(["edit"], instances)}/edit`;
  const client = createInspectionClient(connectHttp(explicitUrl, { pin: true }));
  expect(await client.call("app.info")).toEqual({ appId: "edit", instance: "first" });
  instances.set("edit", "second");
  expect(await client.call("app.info")).toEqual({ appId: "edit", instance: "second" });
});

test("connectHttp with pin prefers non-editor Game Apps over role:editor Apps", async () => {
  const url = await startServer(async (req, res) => {
    const path = req.url ?? "";
    if (path === "/__icicle/apps") {
      res.end(
        JSON.stringify([
          { appId: "main", instance: "i-main", role: "game" },
          { appId: "editor", instance: "i-editor", role: "editor" },
        ]),
      );
      return;
    }
    let body = "";
    for await (const chunk of req) body += chunk;
    const appId = /^\/__icicle\/rpc(?:\/(.+))?$/.exec(path)?.[1] ?? "main";
    const msg = JSON.parse(body);
    const answer = ({ id }: { id: unknown }) => ({
      jsonrpc: "2.0",
      id,
      result: { appId, instance: `i-${appId}` },
    });
    res.end(JSON.stringify(Array.isArray(msg) ? msg.map(answer) : answer(msg)));
  });

  const client = createInspectionClient(connectHttp(url, { pin: true }));
  expect(await client.call("app.info")).toEqual({ appId: "main", instance: "i-main" });
});
