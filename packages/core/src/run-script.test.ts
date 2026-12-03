import { expect, test } from "vitest";
import { type App, type AppMode, createApp } from "./app.ts";
import { defineComponent, type JsonObject, type JsonValue, u32 } from "./component.ts";
import { defineMethod, InspectionMethodKind, InspectionPlugin } from "./inspection.ts";
import { StepNumber } from "./perf.ts";
import { definePlugin } from "./plugin.ts";
import { query, write } from "./query.ts";
import { createScriptRunner, type RunScript, readRunScript, runScriptText } from "./run-script.ts";
import { worldHash } from "./scene.ts";
import { Update } from "./schedule.ts";
import { schema } from "./schema.ts";
import { defineSystem, res } from "./system.ts";
import { Time } from "./time.ts";
import { TomlSyntaxError } from "./toml.ts";

const run = async (app: App, script: RunScript) =>
  createScriptRunner(app, script).runTo(Math.max(0, ...script.steps.map((s) => s.frame)));

async function started(mode: AppMode = "play") {
  let calls = 0;
  const frame = defineMethod({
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
  const report = await run(app, {
    format: "icicle.run@1",
    steps: [{ frame: 2, call: "game.frame" }],
  });
  expect(report).toMatchObject({ ok: true, steps: [{ result: { frame: 0 } }] });
  expect(app.world.resource(StepNumber)?.value).toBe(1);
});

test("a Run Script calls each method after its frame's Steps, frames in order and same frame in file order", async () => {
  const app = await started();
  const report = await run(app, {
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
  const report = await run(app, {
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
    run(app, script as RunScript).then(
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
  await expect(run(app, script)).rejects.toMatchObject({
    kind: "icicle.bad_state",
    message: "steps[0] runs at frame 1, but the App has already run 2 Steps.",
  });
});

test("a Run Script asserts on the log and perf counters like on any other result", async () => {
  const app = await started();
  app.log.write("info", "host", "ready");
  const report = await run(app, {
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
  const report = await run(app, {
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

test('a Run Script file writes null as { "$null" = true } and reads it back as null; JSON is no Run Script file', () => {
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
  expect(() => readRunScript(JSON.stringify(script))).toThrow(TomlSyntaxError);
});

test("a null read from a Run Script file reaches the method as null, and an expected null demands null", async () => {
  const echo = defineMethod({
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
  const report = await run(app, readRunScript(nullsToml));
  expect(report.steps[0]).toMatchObject({
    result: { target: null, items: [1, null] },
    expect: { ok: true },
  });
  const given = readRunScript(nullsToml.replace('target = { "$null" = true }', "target = 0"));
  expect(given.steps[0]?.params).toEqual({ target: 0, items: [1, null] });
  const zero = await run(app, {
    ...given,
    steps: [{ ...given.steps[0], frame: 2 } as never],
  });
  expect(zero.steps[0]?.expect).toEqual({
    ok: false,
    diff: [{ path: "target", expected: null, actual: 0 }],
  });
});

test("createScriptRunner steps one frame at a time and reports executed steps in file order", async () => {
  const app = await started();
  const runner = createScriptRunner(app, {
    format: "icicle.run@1",
    steps: [
      { frame: 2, call: "game.frame", expect: { frame: 2 } },
      { frame: 0, call: "game.frame", expect: { frame: 0 } },
      { frame: 1, call: "game.frame", expect: { frame: 1 } },
    ],
  });
  expect(runner.frame).toBe(0);
  expect(runner.report()).toEqual({ ok: true, steps: [] });

  expect(await runner.stepFrame()).toBe(1);
  expect(runner.frame).toBe(1);
  expect(runner.report()).toEqual({
    ok: true,
    steps: [
      {
        index: 1,
        frame: 0,
        call: "game.frame",
        result: { frame: 0, call: 0 },
        expect: { ok: true },
      },
      {
        index: 2,
        frame: 1,
        call: "game.frame",
        result: { frame: 1, call: 1 },
        expect: { ok: true },
      },
    ],
  });

  expect(await runner.stepFrame()).toBe(2);
  expect(runner.frame).toBe(2);
  expect(runner.report()).toEqual({
    ok: true,
    steps: [
      {
        index: 0,
        frame: 2,
        call: "game.frame",
        result: { frame: 2, call: 2 },
        expect: { ok: true },
      },
      {
        index: 1,
        frame: 0,
        call: "game.frame",
        result: { frame: 0, call: 0 },
        expect: { ok: true },
      },
      {
        index: 2,
        frame: 1,
        call: "game.frame",
        result: { frame: 1, call: 1 },
        expect: { ok: true },
      },
    ],
  });
});

test("runTo runs beforeStep after the current frame's calls and afterStep before the next frame's calls", async () => {
  const events: string[] = [];
  const Counter = defineComponent("game.Counter", { n: u32 });
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        register: [
          Counter,
          defineSystem({
            id: "game.tick",
            on: Update,
            params: { q: query([write(Counter)]) },
            run({ q }) {
              q.forEach((c) => {
                c.n += 1;
                events.push(`step:${c.n}`);
              });
            },
          }),
          defineMethod({
            id: "game.add",
            summary: "Adds delta to the counter.",
            effect: "write",
            params: schema.object({ delta: schema.number() }),
            result: schema.object({ n: schema.number() }),
            handle({ delta }, a) {
              const e = a.world.roots()[0];
              const current = e !== undefined ? (a.world.get(e, Counter)?.n ?? 0) : 0;
              const next = current + delta;
              if (e !== undefined) a.world.insert(e, Counter, { n: next });
              events.push(`call:${next}`);
              return { n: next };
            },
          }),
        ],
      }),
    ],
  });
  await app.start();
  const entity = app.world.spawn([Counter, { n: 0 }]);

  const runner = createScriptRunner(app, {
    format: "icicle.run@1",
    steps: [
      { frame: 0, call: "game.add", params: { delta: 10 } },
      { frame: 1, call: "game.add", params: { delta: 100 } },
      { frame: 2, call: "game.add", params: { delta: 1000 } },
    ],
  });
  const hooks = {
    beforeStep(frame: number) {
      events.push(`before:${frame}:${app.world.get(entity, Counter)?.n}`);
    },
    afterStep(frame: number) {
      events.push(`after:${frame}:${app.world.get(entity, Counter)?.n}`);
    },
  };

  // runTo(0) flushes frame 0 calls without stepping or invoking step hooks.
  const atZero = await runner.runTo(0, hooks);
  expect(atZero).toMatchObject({ ok: true, steps: [{ index: 0, result: { n: 10 } }] });
  expect(events).toEqual(["call:10"]);

  const final = await runner.runTo(2, hooks);
  expect(final.ok).toBe(true);
  expect(final.steps.map((s) => s.result)).toEqual([{ n: 10 }, { n: 111 }, { n: 1112 }]);
  expect(events).toEqual([
    "call:10",
    "before:0:10",
    "step:11",
    "after:1:11",
    "call:111",
    "before:1:111",
    "step:112",
    "after:2:112",
    "call:1112",
  ]);
});

test("two ScriptRunners drive two Apps in lockstep to pinpoint the first diverging frame", async () => {
  const Counter = defineComponent("game.Counter", { n: u32 });
  const build = async (divergeAt: number) => {
    const app = createApp({
      plugins: [
        InspectionPlugin,
        definePlugin({
          name: "game",
          register: [
            Counter,
            defineSystem({
              id: "game.inc",
              on: Update,
              params: { q: query([write(Counter)]), time: res(Time) },
              run({ q, time }) {
                q.forEach((c) => {
                  c.n += time.frame === divergeAt ? 2 : 1;
                });
              },
            }),
            defineMethod({
              id: "game.bump",
              summary: "Adds 10 to the counter.",
              effect: "write",
              params: schema.object({}),
              result: schema.object({}),
              handle(_, a) {
                const e = a.world.roots()[0];
                if (e !== undefined) {
                  a.world.insert(e, Counter, { n: (a.world.get(e, Counter)?.n ?? 0) + 10 });
                }
                return {};
              },
            }),
          ],
        }),
      ],
    });
    await app.start();
    app.world.spawn([Counter, { n: 0 }]);
    return app;
  };

  const script: RunScript = {
    format: "icicle.run@1",
    steps: [
      { frame: 0, call: "game.bump" },
      { frame: 2, call: "game.bump" },
    ],
  };
  const [appA, appB] = [await build(-1), await build(2)];
  const [runnerA, runnerB] = [createScriptRunner(appA, script), createScriptRunner(appB, script)];

  let divergedAt = -1;
  await runnerA.runTo(0);
  await runnerB.runTo(0);
  if (worldHash(appA.world).hash !== worldHash(appB.world).hash) divergedAt = 0;
  for (let frame = 1; divergedAt === -1 && frame <= 5; frame++) {
    await runnerA.stepFrame();
    await runnerB.stepFrame();
    if (worldHash(appA.world).hash !== worldHash(appB.world).hash) divergedAt = frame;
  }

  // Step 3 runs while Time.frame === 2, so the Worlds diverge at frame 3.
  expect(divergedAt).toBe(3);
  expect(runnerA.frame).toBe(3);
  expect(runnerB.frame).toBe(3);
  expect(runnerA.report().steps).toHaveLength(2);
  expect(runnerB.report().steps).toHaveLength(2);
});

test("createScriptRunner with readOnly refuses write and control calls with icicle.forbidden without mutating the World", async () => {
  const Counter = defineComponent("game.RoCounter", { n: u32 });
  const app = createApp({
    plugins: [InspectionPlugin, definePlugin({ name: "game", register: [Counter] })],
  });
  await app.start();
  const e = app.world.spawn([Counter, { n: 1 }]);
  const runner = createScriptRunner(
    app,
    {
      format: "icicle.run@1",
      steps: [
        {
          frame: 0,
          call: "world.mutate_components",
          params: { entity: e, components: { "game.RoCounter": { n: 99 } } },
        },
        { frame: 0, call: "world.get_components", params: { entity: e } },
      ],
    },
    { readOnly: true },
  );
  const report = await runner.runTo(0);
  expect(report.ok).toBe(false);
  expect(report.steps[0]?.error?.kind).toBe("icicle.forbidden");
  expect(report.steps[1]?.error).toBeUndefined();
  expect(app.world.get(e, Counter)?.n).toBe(1);
});
