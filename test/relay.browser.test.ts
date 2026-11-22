import type { IcicleOptions } from "@icicle-engine/vite";
import { afterAll, beforeAll, expect, test } from "vitest";
import { commands } from "vitest/browser";

declare module "vitest/browser" {
  interface BrowserCommands {
    openRelayPage(apps: string[], options?: IcicleOptions): Promise<string>;
    relayCall(url: string, message: object): Promise<{ status: number; body: RpcResponse }>;
    relayPageWrite(path: string, text: string): Promise<string>;
    closeRelayPage(): Promise<void>;
  }
}

interface RpcResponse {
  readonly result?: { readonly methods?: readonly { readonly name: string }[] } & object;
}

let base: string;
beforeAll(async () => {
  base = await commands.openRelayPage(["a", "b"]);
});
afterAll(() => commands.closeRelayPage());

const call = (path: string, method: string) =>
  commands.relayCall(`${base}${path}`, { jsonrpc: "2.0", id: 1, method });

test("an agent outside the browser calls rpc.discover on an App in the page through the Relay", async () => {
  const { status, body } = await call("/__icicle/rpc/a", "rpc.discover");
  expect(status).toBe(200);
  expect(body.result?.methods?.map((m) => m.name)).toEqual(
    expect.arrayContaining(["fixture.host", "fixture.name", "rpc.discover"]),
  );
});

test("the Relay routes by appId to the right one of the page's two Apps", async () => {
  expect((await call("/__icicle/rpc/a", "fixture.name")).body.result).toBe("a");
  expect((await call("/__icicle/rpc/b", "fixture.name")).body.result).toBe("b");
});

test("the page writes a file under the Project root through the Relay", async () => {
  expect(await commands.relayPageWrite(".icicle/out/note.txt", "written by the page")).toBe(
    "written by the page",
  );
});

test("a read-only Relay refuses write and control methods with icicle.forbidden and answers reads", async () => {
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
