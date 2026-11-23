import { expect, test } from "vitest";
import type { Connect } from "./app-sessions.ts";
import { type LoggedCall, logCalls } from "./call-log.ts";

/**
 * Answers `fails` with an error, `waits` with an error of kind `acme.later`, and anything else with
 * a result, echoing which App it reached.
 */
const connect: Connect = (appId) => async (message) => {
  const { id, method } = JSON.parse(message);
  return JSON.stringify(
    method === "fails"
      ? { jsonrpc: "2.0", id, error: { code: -32004, message: "no" } }
      : method === "waits"
        ? {
            jsonrpc: "2.0",
            id,
            error: { code: -32004, message: "later", data: { kind: "acme.later" } },
          }
        : { jsonrpc: "2.0", id, result: appId ?? null },
  );
};
const request = (id: number, method: string, params?: object) =>
  JSON.stringify({ jsonrpc: "2.0", id, method, params });

test("every call made through the logged Connect is logged in the order sent, with its App and whether it failed, and how", async () => {
  const calls: LoggedCall[] = [];
  const logged = logCalls(connect, calls);
  const host = logged();
  const edit = logged("edit");

  const answers = await Promise.all([
    host(request(1, "host.project")),
    edit(request(1, "world.apply", { ops: [] })),
    edit(request(2, "fails", { x: 1 })),
    edit(request(3, "waits")),
  ]);

  expect(answers.map((a) => JSON.parse(a as string).result)).toEqual([
    null,
    "edit",
    undefined,
    undefined,
  ]);
  expect(calls).toEqual([
    { method: "host.project" },
    { appId: "edit", method: "world.apply", params: { ops: [] } },
    { appId: "edit", method: "fails", params: { x: 1 }, failed: true },
    { appId: "edit", method: "waits", failed: true, error: "acme.later" },
  ]);
});

test("a call whose send rejects is logged as failed", async () => {
  const calls: LoggedCall[] = [];
  const gone = logCalls(() => () => Promise.reject(new Error("The App stopped.")), calls)("play");

  await expect(gone(request(1, "app.step", {}))).rejects.toThrow("The App stopped.");
  expect(calls).toEqual([{ appId: "play", method: "app.step", params: {}, failed: true }]);
});
