import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { Update } from "./schedule.ts";
import { defineSystem, logger } from "./system.ts";

const greet = defineSystem({
  id: "game.greet",
  params: { log: logger() },
  run: ({ log }) => {
    log.info("hello", { n: 1 });
    log.debug("details");
  },
});

async function connect() {
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({ name: "game", build: (b) => void b.addSystems(Update, [greet]) }),
    ],
  });
  await app.start();
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("records from Systems and the Host read back by cursor, stamped with the frame and no wall time", async () => {
  const { app, client } = await connect();
  app.step(1 / 60);
  app.log.write("warn", "host", "slow frame");
  expect(await client.call("log.read", {})).toEqual({
    records: [
      { frame: 0, level: "info", source: "game.greet", msg: "hello", data: { n: 1 } },
      { frame: 0, level: "debug", source: "game.greet", msg: "details" },
      { frame: 1, level: "warn", source: "host", msg: "slow frame" },
    ],
    cursor: 3,
  });
  app.step(1 / 60);
  const { records, cursor } = await client.call("log.read", { since: 3 });
  expect(records.map((r) => [r.frame, r.msg])).toEqual([
    [1, "hello"],
    [1, "details"],
  ]);
  expect(cursor).toBe(5);
});

test("a read keeps records at the level and above from the source, and a limit stops its cursor early", async () => {
  const { app, client } = await connect();
  app.step(1 / 60);
  app.log.write("error", "host", "lost device");
  app.log.write("debug", "host", "retrying");
  const msgs = async (params: object) =>
    (await client.call("log.read", params)).records.map((r) => r.msg);
  expect(await msgs({ level: "info" })).toEqual(["hello", "lost device"]);
  expect(await msgs({ source: "host" })).toEqual(["lost device", "retrying"]);
  expect(await client.call("log.read", { source: "host", limit: 1 })).toMatchObject({
    records: [{ msg: "lost device" }],
    cursor: 3,
  });
  await expect(client.call("log.read", { limit: 0 })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "limit",
  });
});

test("a cursor past the end of the log, as of the App before a rebuild, reads every record", async () => {
  const { app, client } = await connect();
  app.step(1 / 60);
  expect(await client.call("log.read", { since: 500 })).toMatchObject({
    records: [{ msg: "hello" }, { msg: "details" }],
    cursor: 2,
  });
});
