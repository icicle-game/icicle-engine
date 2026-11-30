import { describe, expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type ComponentOf,
  defineComponent,
  defineObjectComponent,
  defineTag,
  f32,
  jsonSchema,
  type Tag,
  type Tuple,
  u32,
  vec3f,
  vec4f,
} from "./component.ts";
import { defineMethod, InspectionMethodKind, replaceMethod } from "./inspection-method.ts";
import { defineMessage, type MessageOf } from "./message.ts";
import { definePlugin, definePluginGroup, type Plugin } from "./plugin.ts";
import { parallelQuery, query, read, write } from "./query.ts";
import { AppBuildError, defineKind, disable, order, replace } from "./registry.ts";
import { defineObjectResource, defineResource, type ResourceOf } from "./resource.ts";
import { defineSchedule, FixedUpdate, Update } from "./schedule.ts";
import { schema } from "./schema.ts";
import { defineSystem, defineSystemSet, type PlacedSystem, res, SystemKind } from "./system.ts";
import { Time } from "./time.ts";

describe("declarative metamodel and core API", () => {
  test("custom defineKind works with Kind.define, replace, disable, order and stays invisible to enumeration", async () => {
    interface Node {
      readonly id: string;
      readonly cost: number;
    }
    const NodeKind = defineKind<Node, "add" | "replace" | "disable" | "order">("game.node", {
      verbs: ["add", "replace", "disable", "order"],
    });

    const a = NodeKind.define({ id: "game.a", cost: 1 });
    const b = NodeKind.define({ id: "game.b", cost: 2 }, { after: [a] });
    const c = NodeKind.define({ id: "game.c", cost: 3 });

    expect(Object.keys(a)).toEqual(["id", "cost"]);
    expect(JSON.stringify(a)).toBe('{"id":"game.a","cost":1}');
    expect({ ...a }).toEqual({ id: "game.a", cost: 1 });

    const base: Plugin = definePlugin({
      name: "game.base",
      register: [a, [b, false, null, undefined, c]],
    });
    const mod: Plugin<{ disableC: boolean }> = definePlugin({
      name: "game.mod",
      requires: [base],
      defaults: { disableC: true },
      register: (config) => [
        replace(a, { id: "game.a2", cost: 10 }),
        config.disableC && disable(NodeKind, c),
        order(NodeKind, b, { before: [c] }),
      ],
    });

    const app = createApp({ plugins: [mod] });
    await app.start();
    const entries = app.registry.entries(NodeKind);
    expect(entries.map((e) => [e.id, e.value.cost, e.enabled, e.before, e.after])).toEqual([
      ["game.a", 10, true, [], []],
      ["game.b", 2, true, ["game.c"], ["game.a"]],
      ["game.c", 3, false, [], []],
    ]);
    await app.dispose();
  });

  test("register: (config) => [...] isolates per-App closures and preserves register -> build -> finish order", async () => {
    interface Counter {
      readonly id: string;
      bump(): number;
    }
    const CounterKind = defineKind<Counter, "add">("game.counter", { verbs: ["add"] });
    const events: string[] = [];

    const plugin = definePlugin({
      name: "game.iso",
      defaults: { start: 0 },
      register(config) {
        let n = config.start;
        return [
          CounterKind.define({
            id: "game.c",
            bump: () => ++n,
          }),
        ];
      },
      build(app) {
        events.push(`build:${app.added(CounterKind).length}`);
      },
      finish(app) {
        events.push(`finish:${app.added(CounterKind).length}`);
      },
    });

    const app1 = createApp({ plugins: [[plugin, { start: 10 }]] });
    const app2 = createApp({ plugins: [[plugin, { start: 100 }]] });
    expect(app1.registry.entries(CounterKind)[0]?.value.bump()).toBe(11);
    expect(app2.registry.entries(CounterKind)[0]?.value.bump()).toBe(101);
    expect(app1.registry.entries(CounterKind)[0]?.value.bump()).toBe(12);
    expect(events).toEqual(["build:1", "finish:1", "build:1", "finish:1"]);
  });

  test("Component, Tag, ObjectComponent, Resource, Message and fluent Field modifiers produce exact schemas and defaults", async () => {
    interface Body {
      speed: number;
      tint: Tuple<number, 4>;
      dir: Tuple<number, 3>;
    }
    const Body: ComponentOf<Body> = defineComponent("game.Body", {
      speed: f32.default(2.5).bounds({ min: 0 }).slider({ min: 0, max: 10, step: 0.5 }),
      tint: vec4f.default([1, 1, 1, 1]).color({ premultiplied: true }),
      dir: vec3f.default([0, 1, 0]).animatable(),
    });
    const Flag: Tag = defineTag("game.Flag", { track: true });
    const Label = defineObjectComponent<string>("game.Label");
    interface Score {
      total: number;
    }
    const Score: ResourceOf<Score> = defineResource("game.Score", { total: u32 });
    const Cache = defineObjectResource<Map<string, number>>("game.Cache", { state: false });
    interface Hit {
      damage: number;
    }
    const Hit: MessageOf<Hit> = defineMessage("game.Hit", { damage: f32 });

    expect(Body.version).toBe(1);
    expect(Score.version).toBe(1);
    expect(Label.version).toBe(1);
    expect(Cache.version).toBe(1);
    const schemaJson = jsonSchema(Body);
    const props = schemaJson.properties as Record<string, Record<string, unknown>>;
    expect(props.speed?.default).toBe(2.5);
    expect(props.speed?.minimum).toBe(0);
    expect((props.speed?.["x-icicle"] as Record<string, unknown>)?.slider).toEqual({
      min: 0,
      max: 10,
      step: 0.5,
    });
    expect((props.tint?.["x-icicle"] as Record<string, unknown>)?.color).toEqual({
      space: "linear",
      premultiplied: true,
    });
    expect((props.dir?.["x-icicle"] as Record<string, unknown>)?.animatable).toBe(true);

    const game = definePlugin({
      name: "game",
      register: [Body, Flag, Label, Score, Cache, Hit],
    });
    const app = createApp({ plugins: [game] });
    await app.start();
    const e = app.world.spawn([Body, {}]);
    expect(app.world.get(e, Body)).toEqual({
      speed: 2.5,
      tint: [1, 1, 1, 1],
      dir: [0, 1, 0],
    });
    await app.dispose();
  });

  test("defineSystem, parallelQuery, defineSystemSet, defineSchedule and standalone replace produce bit-identical reports", async () => {
    interface Pos {
      x: number;
    }
    const Pos: ComponentOf<Pos> = defineComponent("game.Pos", { x: f32 });
    const Physics = defineSystemSet("game.physics");
    const Late = defineSchedule("game.late", { edit: "skip", after: [Update] });

    const move: PlacedSystem = defineSystem({
      id: "game.move",
      on: Update,
      in: [Physics],
      params: {
        q: parallelQuery([write(Pos)], { slicePartitions: 4 }),
        time: res(Time),
      },
      run({ q, time }) {
        q.forEach((p) => {
          p.x += time.dt;
        });
      },
    });
    const noop = defineSystem({
      id: "game.noop",
      on: Late,
      run() {},
    });
    const fastMove = defineSystem({
      id: "game.fastMove",
      params: { q: query([write(Pos)]) },
      run({ q }) {
        q.forEach((p) => {
          p.x += 10;
        });
      },
    });

    const base = definePlugin({
      name: "game.base",
      register: [Pos, Physics, Late, move, noop],
    });
    const fast = definePlugin({
      name: "game.fast",
      requires: [base],
      register: [replace(SystemKind, move, fastMove)],
    });

    const group = definePluginGroup("GameGroup", [base]);
    const app1 = createApp({ plugins: [group] });
    const updateSchedule = app1.scheduleReport().schedules.find((s) => s.id === Update);
    const moveInfo = updateSchedule?.systems.find((s) => s.id === "game.move");
    expect(moveInfo?.parallel).toBe("q");
    expect(moveInfo?.slicePartitions).toBe(4);
    expect(moveInfo?.sets).toEqual(["game.physics"]);

    const app2 = createApp({ plugins: [fast] });
    await app2.start();
    const e = app2.world.spawn([Pos, { x: 1 }]);
    app2.step(1 / 60);
    expect(app2.world.get(e, Pos)?.x).toBe(11);
    await app2.dispose();
  });

  test("defineSystem rejects multiple parallelQuery parameters at definition time", () => {
    const A = defineComponent("game.A", { x: f32 });
    expect(() =>
      defineSystem({
        id: "game.bad",
        on: FixedUpdate,
        params: {
          q1: parallelQuery([read(A)]),
          q2: parallelQuery([read(A)]),
        },
        run() {},
      }),
    ).toThrow(/parallelQuery/);
  });

  test("defineMethod, replaceMethod and schema helpers work seamlessly", async () => {
    const ping = defineMethod({
      id: "game.ping",
      summary: "Returns pong.",
      effect: "read",
      params: schema.empty(),
      result: schema.object({ reply: schema.string() }),
      handle: () => ({ reply: "pong" }),
    });
    const clear = defineMethod({
      id: "game.clear",
      summary: "Clears state.",
      effect: "write",
      params: schema.object({ map: schema.record(schema.number()) }),
      result: schema.null(),
      handle: () => null,
    });

    const base = definePlugin({
      name: "game.base",
      register: [ping, clear],
    });
    const override = definePlugin({
      name: "game.override",
      requires: [base],
      register: [replaceMethod(ping, () => ({ reply: "PONG!" }))],
    });

    const app = createApp({ plugins: [override] });
    const entry = app.registry.entries(InspectionMethodKind).find((e) => e.id === "game.ping");
    expect(entry?.value.handle({}, app, { notify: undefined, signal: undefined })).toEqual({
      reply: "PONG!",
    });
    expect(clear.result.check(null, "")).toBeUndefined();
    expect(clear.params.check({ map: { a: 1 } }, "")).toBeUndefined();
    expect(clear.params.check({ map: { a: "bad" } }, "")).toBeDefined();
  });

  test("two copies of a Kind still trigger registry/two-engines through Registrable", () => {
    interface Foo {
      readonly id: string;
    }
    const copy1 = defineKind<Foo, "add">("game.foo", { verbs: ["add"] });
    const copy2 = defineKind<Foo, "add">("game.foo", { verbs: ["add"] });
    const p1 = definePlugin({ name: "game.p1", register: [copy1.define({ id: "game.one" })] });
    const p2 = definePlugin({ name: "game.p2", register: [copy2.define({ id: "game.two" })] });
    try {
      createApp({ plugins: [p1, p2] });
      expect.unreachable();
    } catch (e) {
      expect(e).toBeInstanceOf(AppBuildError);
      expect((e as AppBuildError).issues[0]?.code).toBe("registry/two-engines");
    }
  });
});
