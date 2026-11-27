import { once } from "node:events";
import { createServer, request } from "node:http";
import type { AddressInfo } from "node:net";
import { expect, onTestFinished, test } from "vitest";
import { type LocalInspectionHandler, localInspectionMiddleware } from "./index.ts";

async function startServer(handler: LocalInspectionHandler, withNext = false) {
  const middleware = localInspectionMiddleware(handler);
  let nextCalled = 0;
  const server = createServer((req, res) => {
    void middleware(
      req,
      res,
      withNext
        ? () => {
            nextCalled++;
            res.statusCode = 200;
            res.end("passed-through");
          }
        : undefined,
    );
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  onTestFinished(async () => {
    server.close();
    server.closeAllConnections();
    await once(server, "close");
  });
  const port = (server.address() as AddressInfo).port;
  return {
    base: `http://127.0.0.1:${port}`,
    get nextCalled() {
      return nextCalled;
    },
  };
}

function rawRequest(
  url: string,
  method: string,
  headers: Record<string, string> = {},
  body?: string,
) {
  return new Promise<{ status: number; contentType: string; body: string }>((resolve, reject) => {
    const req = request(url, { method, headers }, async (res) => {
      const chunks: Buffer[] = [];
      for await (const chunk of res) chunks.push(chunk as Buffer);
      resolve({
        status: res.statusCode as number,
        contentType: String(res.headers["content-type"] ?? ""),
        body: Buffer.concat(chunks).toString("utf8"),
      });
    });
    req.on("error", reject);
    req.end(body);
  });
}

test("serves /__icicle/apps and /__icicle/rpc[/<appId>] with consistent JSON and JSON-RPC errors", async () => {
  const seen: { appId?: string; body: string }[] = [];
  const { base } = await startServer({
    apps: () => [{ appId: "main", instance: "inst-1" }],
    async rpc(appId, body) {
      seen.push(appId === undefined ? { body } : { appId, body });
      if (appId === "missing") {
        return {
          kind: "error",
          status: 404,
          code: -32001,
          errorKind: "icicle.unknown_name",
          message: 'No App "missing".',
          candidates: ["main"],
        };
      }
      if (body === "notify") return { kind: "response", response: undefined };
      return {
        kind: "response",
        response: JSON.stringify({ jsonrpc: "2.0", id: 1, result: appId ?? "default" }),
      };
    },
  });

  const apps = await rawRequest(`${base}/__icicle/apps`, "GET");
  expect(apps.status).toBe(200);
  expect(apps.contentType).toContain("application/json");
  expect(JSON.parse(apps.body)).toEqual([{ appId: "main", instance: "inst-1" }]);

  const badAppsMethod = await rawRequest(`${base}/__icicle/apps`, "POST");
  expect(badAppsMethod.status).toBe(405);
  expect(JSON.parse(badAppsMethod.body)).toEqual({ error: "Use GET." });

  const badRpcMethod = await rawRequest(`${base}/__icicle/rpc`, "GET");
  expect(badRpcMethod.status).toBe(405);
  expect(JSON.parse(badRpcMethod.body)).toEqual({ error: "POST a JSON-RPC message." });

  const ok = await rawRequest(`${base}/__icicle/rpc/main`, "POST", {}, '{"a":1}');
  expect(ok.status).toBe(200);
  expect(JSON.parse(ok.body)).toEqual({ jsonrpc: "2.0", id: 1, result: "main" });

  const noContent = await rawRequest(`${base}/__icicle/rpc`, "POST", {}, "notify");
  expect(noContent.status).toBe(204);
  expect(noContent.body).toBe("");

  const unknown = await rawRequest(`${base}/__icicle/rpc/missing`, "POST", {}, "{}");
  expect(unknown.status).toBe(404);
  expect(unknown.contentType).toContain("application/json");
  expect(JSON.parse(unknown.body)).toEqual({
    jsonrpc: "2.0",
    id: null,
    error: {
      code: -32001,
      message: 'No App "missing".',
      data: { kind: "icicle.unknown_name", candidates: ["main"] },
    },
  });

  const notFound = await rawRequest(`${base}/other`, "POST", {}, "{}");
  expect(notFound.status).toBe(404);
  expect(JSON.parse(notFound.body)).toEqual({ error: "Not found; POST to /__icicle/rpc." });

  expect(seen).toEqual([
    { appId: "main", body: '{"a":1}' },
    { body: "notify" },
    { appId: "missing", body: "{}" },
  ]);
});

test("reassembles multi-byte UTF-8 POST bodies split mid-character across TCP chunks without corruption", async () => {
  let received = "";
  const { base } = await startServer({
    apps: () => [],
    async rpc(_appId, body) {
      received = body;
      return { kind: "response", response: JSON.stringify({ echoed: body }) };
    },
  });

  const payload = JSON.stringify({
    jsonrpc: "2.0",
    id: 1,
    method: "echo",
    params: { text: "你好世界😀🚀中文" },
  });
  const bytes = Buffer.from(payload, "utf8");

  const reply = await new Promise<{ status: number; body: string }>((resolve, reject) => {
    const req = request(
      `${base}/__icicle/rpc`,
      { method: "POST", headers: { "Transfer-Encoding": "chunked" } },
      async (res) => {
        const chunks: Buffer[] = [];
        for await (const chunk of res) chunks.push(chunk as Buffer);
        resolve({
          status: res.statusCode as number,
          body: Buffer.concat(chunks).toString("utf8"),
        });
      },
    );
    req.on("error", reject);
    req.on("socket", (socket) => socket.setNoDelay(true));
    // Split every single byte into its own flushed chunk so every multi-byte character crosses chunk boundaries.
    void (async () => {
      for (let i = 0; i < bytes.length; i++) {
        req.write(bytes.subarray(i, i + 1));
        await new Promise((done) => setTimeout(done, 1));
      }
      req.end();
    })();
  });

  expect(reply.status).toBe(200);
  expect(received).toBe(payload);
  expect(received).not.toContain("\ufffd");
  expect(JSON.parse(reply.body)).toEqual({ echoed: payload });
});

test("rejects non-local Host and Origin headers with 403 JSON and accepts local origins", async () => {
  const { base } = await startServer({
    apps: () => [],
    async rpc() {
      return { kind: "response", response: "{}" };
    },
  });

  const badHost = await rawRequest(
    `${base}/__icicle/rpc`,
    "POST",
    { Host: "evil.example:80" },
    "{}",
  );
  expect(badHost.status).toBe(403);
  expect(badHost.contentType).toContain("application/json");
  expect(JSON.parse(badHost.body)).toHaveProperty("error");

  const badOrigin = await rawRequest(
    `${base}/__icicle/rpc`,
    "POST",
    { Origin: "https://evil.example" },
    "{}",
  );
  expect(badOrigin.status).toBe(403);

  for (const origin of [
    "http://localhost:5173",
    "http://127.0.0.1:5173",
    "http://[::1]:5173",
    "http://app.localhost:5173",
  ]) {
    const ok = await rawRequest(`${base}/__icicle/rpc`, "POST", { Origin: origin }, "{}");
    expect(ok.status, origin).toBe(200);
  }
});

test("calls next() for unmatched paths when mounted as middleware", async () => {
  const srv = await startServer(
    {
      apps: () => [],
      async rpc() {
        return { kind: "response", response: "{}" };
      },
    },
    true,
  );
  const res = await rawRequest(`${srv.base}/index.html`, "GET");
  expect(res.status).toBe(200);
  expect(res.body).toBe("passed-through");
  expect(srv.nextCalled).toBe(1);
});
