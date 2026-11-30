import {
  type App,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { afterEach, expect, test } from "vitest";
import { createProtocolCache } from "../cache.ts";
import { entityIndexReader } from "./entities.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

test("after a change of structure the index reads only the Entities that changed, not every one", async () => {
  const main = createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" });
  apps.push(main);
  await main.start();
  const agent = createInspectionClient(serveInspection(main));
  const spawn = (sceneId: string, parent?: string) => ({
    op: "spawn" as const,
    sceneId,
    components: {
      "icicle.Transform": {},
      ...(parent !== undefined && { "icicle.ChildOf": { parent } }),
    },
  });
  await agent.call("world.apply", {
    ops: [spawn("a"), spawn("b"), spawn("c", "a"), ...["d", "e", "f"].map((id) => spawn(id))],
  });
  // Far more Entities than a Chunk holds, which the Change Feed tracks writes by.
  const many = Array.from({ length: 1000 }, (_, i) => `x${i}`);
  await agent.call("world.apply", { ops: many.map((id) => spawn(id)) });
  const toMain = createInspectionClient(serveInspection(main));
  const calls: { method: string; params: Record<string, unknown> }[] = [];
  const call = (method: string, params: Record<string, unknown>) => {
    calls.push({ method, params });
    return toMain.call(method as never, params as never);
  };
  const cache = createProtocolCache(toMain);
  const reader = entityIndexReader(
    call,
    () => cache,
    () => {},
  );
  await cache.pull();
  const first = await reader.index();
  expect(first.selectable).toEqual(["a", "c", "b", "d", "e", "f", ...many]);
  expect(calls.filter((c) => c.method === "world.query").length).toBeGreaterThan(0);

  calls.length = 0;
  await agent.call("world.apply", {
    ops: [
      spawn("g", "b"),
      { op: "reparent", entity: "c", parent: "b" },
      { op: "insert", entity: "e", components: { "icicle.SceneId": "e2" } },
      { op: "despawn", entity: "f" },
    ],
  });
  await cache.pull();
  const next = await reader.index();
  expect(next.selectable).toEqual(["a", "b", "g", "c", "d", "e2", ...many]);
  const c = next.entityOf("c") as number;
  expect(next.sceneIdOf(next.parentOf(c) as number)).toBe("b");
  expect(next.componentsOf(next.entityOf("g") as number)).toContain("icicle.ChildOf");
  expect(calls.some((m) => m.method === "world.query")).toBe(false);
  const read = calls.filter((m) => m.method === "world.get_components");
  expect(read.length).toBeLessThan(many.length / 2);
});
