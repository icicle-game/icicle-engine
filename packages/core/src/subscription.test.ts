import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { ComponentKind, defineComponent, f32 } from "./component.ts";
import { defineMethod, InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { query, write } from "./query.ts";
import { Update } from "./schedule.ts";
import { schema } from "./schema.ts";
import { defineSystem } from "./system.ts";
import { TransformPlugin } from "./transform.ts";

const Health = defineComponent("game.Health", { hp: f32 });
const Poison = defineComponent("game.Poison", { dose: f32 });
const poison = defineSystem({
  id: "game.poison",
  params: { q: query([write(Poison)]) },
  run: ({ q }) =>
    q.forEach((p) => {
      p.dose += 1;
    }),
});
const game = definePlugin({
  name: "game",
  build: (app) =>
    void app.add(ComponentKind, Health).add(ComponentKind, Poison).addSystems(Update, [poison]),
});

async function start() {
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  /** A client whose notifications land in `inbox`, parsed. */
  const pushing = () => {
    const inbox: { method: string; params: Record<string, unknown> }[] = [];
    const client = createInspectionClient(
      serveInspection(app, { notify: (message) => inbox.push(JSON.parse(message)) }),
    );
    return { client, inbox };
  };
  return { app, pushing, other: createInspectionClient(serveInspection(app)) };
}

test("a subscriber to world.changes is notified once of another client's spawn, and not after unsubscribing", async () => {
  const { app, pushing, other } = await start();
  const { client, inbox } = pushing();
  const { subscription } = await client.call("rpc.subscribe", { method: "world.changes" });

  const spawned = await other.call("world.spawn_entity", { components: { "game.Health": {} } });
  app.step(1 / 60);
  expect(inbox).toEqual([
    {
      jsonrpc: "2.0",
      method: "rpc.notify",
      params: {
        subscription,
        result: {
          cursor: spawned.cursor,
          structural: [{ kind: "spawn", entity: spawned.entity, components: ["game.Health"] }],
          changed: [{ entity: spawned.entity, components: ["game.Health"] }],
        },
      },
    },
  ]);

  await client.call("rpc.unsubscribe", { subscription });
  await other.call("world.spawn_entity", { components: { "game.Health": {} } });
  app.step(1 / 60);
  expect(inbox).toHaveLength(1);
});

test("a subscriber hears of a System's writes after each Step, filtered by the params it gave", async () => {
  const { app, pushing, other } = await start();
  const { entity } = await other.call("world.spawn_entity", {
    components: { "game.Health": {}, "game.Poison": {} },
  });
  const { client, inbox } = pushing();
  const { subscription, result } = await client.call("rpc.subscribe", {
    method: "world.changes",
    params: { components: ["game.Poison"] },
  });
  expect(result).toMatchObject({ structural: [], changed: [] });

  app.step(1 / 60);
  app.step(1 / 60);
  expect(inbox.map((n) => n.params)).toEqual([
    {
      subscription,
      result: expect.objectContaining({ changed: [{ entity, components: ["game.Poison"] }] }),
    },
    {
      subscription,
      result: expect.objectContaining({ changed: [{ entity, components: ["game.Poison"] }] }),
    },
  ]);
});

test("only a client that can be pushed to subscribes, to a read method with since, and unsubscribes only its own", async () => {
  const { pushing, other } = await start();
  await expect(other.call("rpc.subscribe", { method: "world.changes" })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
  const { client } = pushing();
  await expect(client.call("rpc.subscribe", { method: "world.chnages" })).rejects.toMatchObject({
    kind: "icicle.method_not_found",
    path: "method",
    candidates: ["world.changes"],
  });
  await expect(client.call("rpc.subscribe", { method: "world.hash" })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "method",
  });
  await expect(
    client.call("rpc.subscribe", { method: "world.changes", params: { since: 3 } }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "params.since" });

  const { subscription } = await client.call("rpc.subscribe", { method: "log.read" });
  await expect(pushing().client.call("rpc.unsubscribe", { subscription })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "subscription",
  });
});

test("a subscriber hears of the GlobalTransform a Redraw placed after a write to a Transform", async () => {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const inbox: { params: { result: { changed: unknown[] } } }[] = [];
  const client = createInspectionClient(
    serveInspection(app, { notify: (message) => inbox.push(JSON.parse(message)) }),
  );
  const { entity } = await client.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
  });
  app.step(0);
  await client.call("rpc.subscribe", {
    method: "world.changes",
    params: { components: ["icicle.GlobalTransform"] },
  });
  await client.call("world.mutate_components", {
    entity,
    components: { "icicle.Transform": { translation: [1, 2, 3] } },
  });
  expect(inbox).toEqual([]);
  app.redraw();
  expect(inbox.map((n) => n.params.result.changed)).toEqual([
    [{ entity, components: ["icicle.GlobalTransform"] }],
  ]);
});

test("a connection that has ended is read for no more, hears nothing and refuses every later call", async () => {
  let reads = 0;
  const feed = defineMethod({
    id: "game.feed",
    summary: "Counts its reads.",
    effect: "read",
    params: schema.object({ since: schema.optional(schema.integer()) }),
    result: schema.object({ records: schema.array(schema.integer()), cursor: schema.integer() }),
    handle: () => ({ records: [++reads], cursor: 0 }),
  });
  const app = createApp({
    plugins: [InspectionPlugin, definePlugin({ name: "game", register: [feed] })],
  });
  await app.start();
  const connect = (inbox: string[], signal?: AbortSignal) =>
    createInspectionClient(serveInspection(app, { notify: (n) => inbox.push(n), signal }));
  const ended = new AbortController();
  const gone: string[] = [];
  const client = connect(gone, ended.signal);
  await client.call("rpc.subscribe", { method: "game.feed" });
  app.step(1 / 60);
  expect([reads, gone.length]).toEqual([2, 1]);

  ended.abort();
  app.step(1 / 60);
  expect([reads, gone.length]).toEqual([2, 1]);
  await expect(client.call("app.info")).rejects.toMatchObject({ kind: "icicle.disconnected" });

  // Another client's subscriptions go on.
  const stays: string[] = [];
  await connect(stays).call("rpc.subscribe", { method: "game.feed" });
  app.step(1 / 60);
  expect([stays.length, gone.length]).toEqual([1, 1]);
});
