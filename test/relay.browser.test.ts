import type { Nullable, Optional } from "@icicle-engine/core";
import type { IcicleOptions } from "@icicle-engine/vite";
import { afterAll, beforeAll, describe, expect, test } from "vitest";
import { commands } from "vitest/browser";
import { FaultKind } from "../packages/host-node/src/fixtures/faults.ts";
import type { RelayRoot } from "./relay-commands.ts";

declare module "vitest/browser" {
  interface BrowserCommands {
    openRelayPage(apps: string[], options?: IcicleOptions, root?: RelayRoot): Promise<string>;
    relayCall(url: string, message: object): Promise<{ status: number; body: RpcResponse }>;
    relayApps(base: string): Promise<{ appId: string; instance?: string }[]>;
    relayMcp(
      url: string,
      calls: { name: string; arguments: Record<string, unknown> }[],
      flags?: string[],
    ): Promise<McpResult[]>;
    relayPageWrite(path: string, text: string): Promise<string>;
    takeRelayFile(path: string, bytes: number): Promise<number[]>;
    /** `null` removes the file or directory. */
    relayWriteFile(
      root: RelayRoot,
      path: string,
      text: Nullable<string>,
      encoding?: "base64",
    ): Promise<void>;
    closeRelayPage(root?: RelayRoot): Promise<void>;
  }
}

interface McpResult {
  readonly content: readonly { readonly type: string; readonly text?: string }[];
  readonly structuredContent?: unknown;
  readonly isError?: boolean;
}

interface RpcResponse {
  readonly result?: unknown;
  readonly error?: { readonly code: number; readonly data: { readonly kind: string } };
}

// The page mounts its Apps one after another, each starting its Task Pool Workers on a cold dev
// server: seconds apiece when idle, 10–20 s apiece while the rest of the suite loads the machine.
const mountTimeout = 180_000;

let base: string;
beforeAll(async () => {
  base = await commands.openRelayPage(["a", "b", "faults", "render", "scene"]);
}, mountTimeout);
afterAll(() => commands.closeRelayPage());

const call = (path: string, method: string) =>
  commands.relayCall(`${base}${path}`, { jsonrpc: "2.0", id: 1, method });

test("an agent outside the browser calls rpc.discover on an App in the page through the Relay", async () => {
  const { status, body } = await call("/__icicle/rpc/a", "rpc.discover");
  expect(status).toBe(200);
  const { methods } = body.result as { methods: { name: string }[] };
  expect(methods.map((m) => m.name)).toEqual(
    expect.arrayContaining(["fixture.host", "fixture.name", "rpc.discover"]),
  );
});

test("the Relay routes by appId to the right one of the page's two Apps", async () => {
  expect((await call("/__icicle/rpc/a", "fixture.name")).body.result).toBe("a");
  expect((await call("/__icicle/rpc/b", "fixture.name")).body.result).toBe("b");
});

test("GET /__icicle/apps lists each App's Instance Id as app.info and host.apps give it, and the new one after a rebuild", async () => {
  const listed = async () => (await commands.relayApps(base)).find((a) => a.appId === "b");
  const info = async () => (await call("/__icicle/rpc/b", "app.info")).body.result;
  const host = async () =>
    ((await call("/__icicle/rpc/b", "host.apps")).body.result as { appId: string }[]).find(
      (a) => a.appId === "b",
    );
  const { instance } = (await info()) as { instance: string };
  expect(await listed()).toEqual({ appId: "b", instance });
  expect(await host()).toMatchObject({ instance });

  await commands.relayCall(`${base}/__icicle/rpc/b`, {
    jsonrpc: "2.0",
    id: 1,
    method: "host.rebuild_app",
    params: { appId: "b" },
  });
  const rebuilt = (await info()) as { instance: string };
  expect(rebuilt.instance).not.toBe(instance);
  expect(await listed()).toEqual({ appId: "b", instance: rebuilt.instance });
  expect(await host()).toMatchObject({ instance: rebuilt.instance });
});

test("icicle-mcp --read-only on the Relay's url without an appId calls the latest App, with its check batched along", async () => {
  const latest = (await commands.relayApps(base)).at(-1);
  const [info] = await commands.relayMcp(
    `${base}/__icicle/rpc`,
    [{ name: "icicle_call", arguments: { method: "app.info" } }],
    ["--read-only"],
  );
  expect(info?.isError).toBeFalsy();
  const text = info?.content.find((c) => c.type === "text")?.text ?? "null";
  expect(JSON.parse(text)).toMatchObject({ instance: latest?.instance });
});

test("the page writes a file under the Project root through the Relay", async () => {
  expect(await commands.relayPageWrite(".icicle/out/note.txt", "written by the page")).toBe(
    "written by the page",
  );
});

test("render.screenshot in an App Worker writes its PNG under the Project root through the page", async () => {
  const { body } = await commands.relayCall(`${base}/__icicle/rpc/render`, {
    jsonrpc: "2.0",
    id: 1,
    method: "render.screenshot",
    params: { path: ".icicle/out/shot.png" },
  });
  expect(body).toMatchObject({
    result: { path: ".icicle/out/shot.png", width: 8, likelyBlank: false },
  });
  const signature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
  expect(await commands.takeRelayFile(".icicle/out/shot.png", 8)).toEqual(signature);
});

test("an MCP client of icicle-mcp --url writes and reads an App in the page through the Relay, and screenshots it", async () => {
  const call = (method: string, params: object) => ({
    name: "icicle_call",
    arguments: { method, params },
  });
  const [spawned, read, shot] = await commands.relayMcp(`${base}/__icicle/rpc/render`, [
    call("world.spawn_entity", { sceneId: "mcp-probe", components: {} }),
    call("world.get_components", { entity: "mcp-probe" }),
    { name: "icicle_screenshot", arguments: { name: "mcp" } },
  ]);
  const textOf = (result: Optional<McpResult>) =>
    JSON.parse(result?.content.find((c) => c.type === "text")?.text ?? "null");
  expect(spawned?.isError).toBeFalsy();
  expect(textOf(read)).toMatchObject({ sceneId: "mcp-probe", components: {} });

  expect(shot?.structuredContent).toMatchObject({
    path: ".icicle/out/mcp.png",
    width: 8,
    likelyBlank: false,
  });
  const [image, link] = shot?.content ?? [];
  // A PNG's signature, base64-encoded.
  expect(image).toMatchObject({ type: "image", mimeType: "image/png", data: /^iVBORw0KGgo/ });
  expect(link).toMatchObject({
    type: "resource_link",
    uri: expect.stringMatching(/\/test\/relay-page\/\.icicle\/out\/mcp\.png$/),
  });
  const signature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
  expect(await commands.takeRelayFile(".icicle/out/mcp.png", 8)).toEqual(signature);
});

test("an App Worker of the default render Plugins draws forward+ and icicle.2d into its canvas", async () => {
  const scene = (method: string) =>
    commands.relayCall(`${base}/__icicle/rpc/scene`, { jsonrpc: "2.0", id: 1, method, params: {} });
  const drawn = (snapshot: unknown) =>
    (snapshot as { passes: { feature: string; drawBuckets?: object }[] }).passes.filter(
      (p) => ["icicle.opaque", "icicle.transparent2d"].includes(p.feature) && p.drawBuckets,
    ).length;
  // The App keeps stepping; wait for a frame after the Mesh loads and its pipelines compile, for
  // as long as the test may take.
  let snapshot: unknown = { passes: [] };
  while (drawn(snapshot) < 2) {
    await scene("render.ready");
    await new Promise((resolve) => setTimeout(resolve, 50));
    snapshot = (await scene("render.graph_snapshot")).body.result;
  }
  expect(drawn(snapshot)).toBe(2);
  const { body } = await scene("render.screenshot");
  expect(body).toMatchObject({ result: { width: 16, height: 8, likelyBlank: false } });
});

test("render.set_window_size through the Relay resizes an App Worker's canvas from the next frame, the World as it was", async () => {
  const rpc = async (method: string, params: object = {}) =>
    (
      await commands.relayCall(`${base}/__icicle/rpc/render`, {
        jsonrpc: "2.0",
        id: 1,
        method,
        params,
      })
    ).body;
  await rpc("app.pause");
  const { result: before } = await rpc("world.hash");

  expect(await rpc("render.set_window_size", { width: 6, height: 6 })).toMatchObject({
    result: {},
  });
  expect((await rpc("world.hash")).result).toEqual(before);
  expect(await rpc("render.set_window_size", { width: 0, height: 6 })).toMatchObject({
    error: { data: { kind: "icicle.invalid_params" } },
  });

  await rpc("app.step");
  expect(await rpc("render.view_info")).toMatchObject({
    result: { views: [{ viewport: [0, 0, 6, 6] }] },
  });
  expect(await rpc("render.screenshot")).toMatchObject({
    result: { width: 6, height: 6, likelyBlank: false },
  });
});

test("an agent outside the browser adds a Window to an App in the page with host.add_window and removes it with host.remove_window", async () => {
  const rpc = async (method: string, params: object = {}) =>
    (
      await commands.relayCall(`${base}/__icicle/rpc/render`, {
        jsonrpc: "2.0",
        id: 1,
        method,
        params,
      })
    ).body;
  const windows = async () =>
    ((await rpc("render.view_info")).result as { windows: { id: string }[] }).windows.map(
      (w) => w.id,
    );
  const side = { appId: "render", window: "side" };
  expect(await rpc("host.add_window", side)).toEqual({ jsonrpc: "2.0", id: 1, result: null });
  expect(await rpc("host.add_window", side)).toMatchObject({ result: null });
  expect(await windows()).toEqual(["main", "side"]);
  expect(await rpc("host.remove_window", side)).toMatchObject({ result: null });
  expect(await windows()).toEqual(["main"]);
  expect(await rpc("host.remove_window", side)).toMatchObject({
    error: { data: { kind: "icicle.unknown_name" } },
  });
});

describe("errors nothing catches in an App's Workers", () => {
  // biome-ignore lint/suspicious/noExplicitAny: each test knows the result it asked for.
  const rpc = async (method: string, params: object = {}): Promise<any> =>
    (
      await commands.relayCall(`${base}/__icicle/rpc/faults`, {
        jsonrpc: "2.0",
        id: 1,
        method,
        params,
      })
    ).body.result;
  const fault = (thread: "AppFault" | "TaskFault", kind: number) =>
    rpc("world.spawn_entity", { components: { [`faults.${thread}`]: { kind } } });
  const app = async () =>
    ((await rpc("host.apps")) as { appId: string; status: string; lastError?: string }[]).find(
      (a) => a.appId === "faults",
    );
  /** The newest error the Host logged, once it matches `pattern`, for as long as the test may take. */
  const logged = (pattern: RegExp) =>
    expect
      .poll(
        async () => {
          const { records } = await rpc("log.read", { level: "error", source: "host" });
          return (records as { msg: string }[]).at(-1)?.msg;
        },
        { timeout: 60_000 },
      )
      .toMatch(pattern);
  const at = String.raw`\(at \S*faults\.ts[^:\s]*:\d+:\d+\)`;

  test("an App Worker's error thrown outside any Step, and its unhandled rejection, reach the App's log and lastError with the file, line and column", async () => {
    await fault("AppFault", FaultKind.throwLater);
    const thrown = new RegExp(`thrown later on the App Thread.* ${at}$`);
    await logged(thrown);
    expect(await app()).toMatchObject({
      status: "running",
      lastError: expect.stringMatching(thrown),
    });

    await fault("AppFault", FaultKind.reject);
    const rejected = new RegExp(`rejected on the App Thread ${at}$`);
    await logged(rejected);
    expect(await app()).toMatchObject({
      status: "running",
      lastError: expect.stringMatching(rejected),
    });
  });

  test("a Task Pool Worker's error thrown outside any task, and its unhandled rejection, reach the App's log and lastError naming that Worker, and the App keeps running", async () => {
    await fault("TaskFault", FaultKind.throwLater);
    const thrown = new RegExp(`^Task Pool Worker 1: .*thrown later on a Task Pool Worker ${at}$`);
    await logged(thrown);
    expect(await app()).toMatchObject({
      status: "running",
      lastError: expect.stringMatching(thrown),
    });

    await fault("TaskFault", FaultKind.reject);
    const rejected = new RegExp(`^Task Pool Worker 1: .*rejected on a Task Pool Worker ${at}$`);
    await logged(rejected);
    expect(await app()).toMatchObject({
      status: "running",
      lastError: expect.stringMatching(rejected),
    });
  });

  // It leaves the App paused, with the fault Entity still there.
  let unfinished: number;
  test("when a Task Pool Worker cannot finish its task, the App pauses with an error naming the System and the Worker instead of hanging", async () => {
    unfinished = (await fault("TaskFault", FaultKind.throwNonError)).entity;
    const reason =
      'The Driver paused: a Step failed: System "faults.task" failed on Task Pool Worker 1: undefined';
    await logged(new RegExp(`^${reason.replace(/[.()]/g, "\\$&")}$`));
    expect(await app()).toMatchObject({ status: "paused", lastError: reason });
  });

  // Last: the App's only Task Pool Worker is gone for good.
  test("when a Task Pool Worker calls close(), the App pauses with an error naming the System and the Worker instead of hanging", async () => {
    await rpc("world.despawn_entity", { entity: unfinished });
    await fault("TaskFault", FaultKind.exit);
    await rpc("app.resume");
    const reason =
      'The Driver paused: a Step failed: System "faults.task" failed: Task Pool Worker 1 died: it called close()';
    await logged(new RegExp(`^${reason.replace(/[.()]/g, "\\$&")}$`));
    expect(await app()).toMatchObject({ status: "paused", lastError: reason });
  });
});

test("a read-only Relay refuses write and control methods with icicle.forbidden and answers reads", {
  timeout: mountTimeout,
}, async () => {
  base = await commands.openRelayPage(["a", "b"], { readOnly: true });
  const paused = await call("/__icicle/rpc/a", "app.pause");
  expect(paused.body).toMatchObject({
    error: { code: -32003, data: { kind: "icicle.forbidden" } },
  });
  expect((await call("/__icicle/rpc/a", "fixture.name")).body.result).toBe("a");
});

test("the plugin's headers make the page cross-origin isolated, so the App gets shared memory", async () => {
  expect((await call("/__icicle/rpc/a", "fixture.host")).body.result).toMatchObject({
    sharedMemory: true,
  });
});

test("the Relay is HTTP and cannot push, so rpc.subscribe through it fails with icicle.bad_state", async () => {
  const { body } = await commands.relayCall(`${base}/__icicle/rpc/a`, {
    jsonrpc: "2.0",
    id: 1,
    method: "rpc.subscribe",
    params: { method: "world.changes" },
  });
  expect(body).toMatchObject({ error: { data: { kind: "icicle.bad_state" } } });
});
