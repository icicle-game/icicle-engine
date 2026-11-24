import { expect, test } from "vitest";
import { type AppMode, createApp } from "./app.ts";
import type { JsonObject, JsonValue } from "./component.ts";
import { InspectionMethodKind, InspectionPlugin, inspectionMethod } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { type RunScript, readRunScript, runScript, runScriptText } from "./run-script.ts";
import { schema } from "./schema.ts";
import { Time } from "./time.ts";

async function started(mode: AppMode = "play") {
  let calls = 0;
  const frame = inspectionMethod({
    id: "game.frame",
    summary: "Says how many Steps ran and how many calls came before.",
    effect: "read",
    params: schema.object({}),
    result: schema.object({ frame: schema.number(), call: schema.number() }),
    handle: (_, app) => ({ frame: app.world.resource(Time).frame, call: calls++ }),
  });
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({ name: "game", build: (b) => void b.add(InspectionMethodKind, frame) }),
    ],
    mode,
  });
  await app.start();
  return app;
}

test("in Edit Mode, where time stands still, a step's frame counts the Steps run", async () => {
  const app = await started("edit");
  let steps = 0;
  const counting = Object.assign(Object.create(app), {
    step(dt: number) {
      app.step(dt);
      steps++;
    },
  });
  const report = await runScript(counting, {
    format: "icicle.run@1",
    steps: [{ frame: 2, call: "game.frame" }],
  });
  expect(report).toMatchObject({ ok: true, steps: [{ result: { frame: 0 } }] });
  expect(steps).toBe(2);
});

test("a Run Script calls each method after its frame's Steps, frames in order and same frame in file order", async () => {
  const app = await started();
  const report = await runScript(app, {
    format: "icicle.run@1",
    steps: [
      { frame: 3, call: "game.frame" },
      { frame: 0, call: "game.frame", params: {} },
      { frame: 3, call: "game.frame" },
      { frame: 1, call: "game.frame" },
    ],
  });
  expect(report).toEqual({
    ok: true,
    steps: [
      { index: 0, frame: 3, call: "game.frame", result: { frame: 3, call: 2 } },
      { index: 1, frame: 0, call: "game.frame", result: { frame: 0, call: 0 } },
      { index: 2, frame: 3, call: "game.frame", result: { frame: 3, call: 3 } },
      { index: 3, frame: 1, call: "game.frame", result: { frame: 1, call: 1 } },
    ],
  });
  expect(app.world.resource(Time).frame).toBe(3);
});

test("expect matches a subset of the result and locates every mismatch by path", async () => {
  const app = await started();
  const report = await runScript(app, {
    format: "icicle.run@1",
    steps: [
      { frame: 2, call: "game.frame", expect: { frame: 2 } },
      { frame: 2, call: "game.frame", expect: { frame: { $gte: 2 }, call: { $lte: 1 } } },
      { frame: 2, call: "game.frame", expect: { frame: { $approx: [2.05, 0.1] } } },
      {
        frame: 3,
        call: "game.frame",
        expect: { frame: { $approx: [2, 0.5] }, call: 9, missing: [1] },
      },
    ],
  });
  expect(report.ok).toBe(false);
  expect(report.steps.map((s) => s.expect)).toEqual([
    { ok: true },
    { ok: true },
    { ok: true },
    {
      ok: false,
      diff: [
        { path: "frame", expected: { $approx: [2, 0.5] }, actual: 3 },
        { path: "call", expected: 9, actual: 3 },
        { path: "missing", expected: [1] },
      ],
    },
  ]);
  expect(report.steps[3]).toMatchObject({ index: 3, frame: 3, call: "game.frame" });
});

test("a script that is not a Run Script fails before any Step with the path to the problem", async () => {
  const app = await started();
  const fails = (script: unknown) =>
    runScript(app, script as RunScript).then(
      () => undefined,
      (e: unknown) => e,
    );
  expect(await fails({ format: "icicle.run@2", steps: [] })).toMatchObject({
    kind: "icicle.invalid_script",
    path: "format",
    message: 'Invalid Run Script: "format" must be "icicle.run@1".',
  });
  expect(
    await fails({ format: "icicle.run@1", steps: [{ frame: -1, call: "game.frame" }] }),
  ).toMatchObject({ kind: "icicle.invalid_script", path: "steps[0].frame" });
  expect(
    await fails({
      format: "icicle.run@1",
      steps: [{ frame: 1, call: "game.frame", expect: { a: [{ $approx: [1] }] } }],
    }),
  ).toMatchObject({
    kind: "icicle.invalid_script",
    path: "steps[0].expect.a[0].$approx",
    message: 'Invalid Run Script: "steps[0].expect.a[0].$approx" must be [value, tolerance].',
  });
  expect(
    await fails({
      format: "icicle.run@1",
      steps: [{ frame: 1, call: "game.frame", expect: { $gt: 1 } }],
    }),
  ).toMatchObject({ path: "steps[0].expect.$gt" });
  expect(app.world.resource(Time).frame).toBe(0);
});

test("a step whose frame has already passed fails the run before anything is called", async () => {
  const app = await started();
  app.step(1 / 60);
  app.step(1 / 60);
  const script: RunScript = { format: "icicle.run@1", steps: [{ frame: 1, call: "game.frame" }] };
  await expect(runScript(app, script)).rejects.toMatchObject({
    kind: "icicle.bad_state",
    message: "steps[0] runs at frame 1, but the App has already run 2 Steps.",
  });
});

test("a Run Script asserts on the log and perf counters like on any other result", async () => {
  const app = await started();
  app.log.write("info", "host", "ready");
  const report = await runScript(app, {
    format: "icicle.run@1",
    steps: [
      { frame: 1, call: "log.read", expect: { records: [{ frame: 0, msg: "ready" }] } },
      {
        frame: 1,
        call: "perf.read",
        params: { names: ["icicle.entities"] },
        expect: { frame: 1, counters: { "icicle.entities": 0 } },
      },
    ],
  });
  expect(report.ok).toBe(true);
});

test("a failing call records its error, fails its expect and the run goes on", async () => {
  const app = await started();
  const report = await runScript(app, {
    format: "icicle.run@1",
    steps: [
      { frame: 1, call: "game.nope", expect: { hash: "00" } },
      { frame: 1, call: "game.frame", params: { nope: 1 } },
      { frame: 2, call: "game.frame", expect: { frame: 2 } },
    ],
  });
  expect(report).toEqual({
    ok: false,
    steps: [
      {
        index: 0,
        frame: 1,
        call: "game.nope",
        error: {
          code: -32601,
          kind: "icicle.method_not_found",
          message: 'Method "game.nope" is not registered.',
          hint: "Call rpc.discover to list every method.",
          candidates: [],
        },
        expect: { ok: false },
      },
      {
        index: 1,
        frame: 1,
        call: "game.frame",
        error: {
          code: -32602,
          kind: "icicle.invalid_params",
          message: 'Invalid params: "nope" is not a known property.',
          path: "nope",
        },
      },
      {
        index: 2,
        frame: 2,
        call: "game.frame",
        result: { frame: 2, call: 0 },
        expect: { ok: true },
      },
    ],
  });
});

const nullsToml = `format = "icicle.run@1"

[[steps]]
frame = 1
call = "game.echo"

[steps.params]
target = { "$null" = true }
items = [1, { "$null" = true }]

[steps.expect]
target = { "$null" = true }
items = [1, { "$null" = true }]
`;

test('a Run Script file writes null as { "$null" = true } and reads it back as null, from TOML or JSON', () => {
  const script: RunScript = {
    format: "icicle.run@1",
    steps: [
      {
        frame: 1,
        call: "game.echo",
        params: { target: null, items: [1, null] },
        expect: { target: null, items: [1, null] },
      },
    ],
  };
  expect(runScriptText(script)).toBe(nullsToml);
  expect(readRunScript(nullsToml)).toEqual(script);
  const json = {
    format: "icicle.run@1",
    steps: [{ frame: 1, call: "a", params: { x: { $null: true } } }],
  };
  expect(readRunScript(JSON.stringify(json))).toEqual({
    format: "icicle.run@1",
    steps: [{ frame: 1, call: "a", params: { x: null } }],
  });
});

test("a null read from a Run Script file reaches the method as null, and an expected null demands null", async () => {
  const echo = inspectionMethod({
    id: "game.echo",
    summary: "Returns its params.",
    effect: "read",
    params: schema.object({ target: schema.raw<JsonValue>({}), items: schema.raw<JsonValue>({}) }),
    result: schema.raw<JsonObject>({}),
    handle: (params) => params,
  });
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({ name: "game", build: (b) => void b.add(InspectionMethodKind, echo) }),
    ],
  });
  await app.start();
  const report = await runScript(app, readRunScript(nullsToml));
  expect(report.steps[0]).toMatchObject({
    result: { target: null, items: [1, null] },
    expect: { ok: true },
  });
  const given = readRunScript(nullsToml.replace('target = { "$null" = true }', "target = 0"));
  expect(given.steps[0]?.params).toEqual({ target: 0, items: [1, null] });
  const zero = await runScript(app, {
    ...given,
    steps: [{ ...given.steps[0], frame: 2 } as never],
  });
  expect(zero.steps[0]?.expect).toEqual({
    ok: false,
    diff: [{ path: "target", expected: null, actual: 0 }],
  });
});
