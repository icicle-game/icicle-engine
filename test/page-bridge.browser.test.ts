import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, mount } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";

const gameA = new URL("./relay-page/game-a.ts", import.meta.url);
const gameB = new URL("./relay-page/game-b.ts", import.meta.url);

test("two Apps on one page each answer the clients connected to their appId", async () => {
  await mount(gameA, { appId: "a", inspect: true });
  await mount(gameB, { appId: "b", inspect: true });
  const a = createInspectionClient(connect("a"));
  const b = createInspectionClient(connect("b"));
  const again = createInspectionClient(connect("a"));
  expect(await Promise.all([a, b, again].map((c) => c.call("fixture.name")))).toEqual([
    "a",
    "b",
    "a",
  ]);
});

test("the App Worker's Host reports shared memory and blocking on a cross-origin isolated page", async () => {
  await mount(gameA, { appId: "host", inspect: true });
  expect(await createInspectionClient(connect("host")).call("fixture.host")).toEqual({
    sharedMemory: true,
    threads: true,
    canBlock: true,
    coreBudget: navigator.hardwareConcurrency,
  });
});

test("an App mounts in Play Mode unless mounted in Edit Mode", async () => {
  await mount(gameA, { appId: "edit", inspect: true, mode: "edit" });
  expect(await createInspectionClient(connect("edit")).call("app.info")).toEqual({ mode: "edit" });
  await mount(gameA, { appId: "play", inspect: true });
  expect(await createInspectionClient(connect("play")).call("app.info")).toEqual({ mode: "play" });
});

test("an App mounted without inspect has no Inspection Protocol to connect to", async () => {
  await mount(gameA, { appId: "closed" });
  expect(() => connect("closed")).toThrow(expect.objectContaining({ kind: "icicle.forbidden" }));
  expect(() => connect("nope")).toThrow(expect.objectContaining({ kind: "icicle.unknown_name" }));
});

test("a Game that fails to start rejects the mount and frees its appId", async () => {
  const broken = new URL("./relay-page/missing-game.ts", import.meta.url);
  await expect(mount(broken, { appId: "broken" })).rejects.toThrow(/failed to start/);
  await mount(gameB, { appId: "broken", inspect: true });
  expect(await createInspectionClient(connect("broken")).call("fixture.name")).toBe("b");
});
