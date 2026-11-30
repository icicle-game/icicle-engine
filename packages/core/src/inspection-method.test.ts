import { expect, test } from "vitest";
import { defineMethod, type MethodOf } from "./inspection-method.ts";
import { schema } from "./schema.ts";

// What these Schemas must match is in InspectionMethods, so every drift here is a compile error.

const read = { summary: "Reads.", effect: "read" } as const;
const list = {
  ...read,
  id: "asset.list",
  params: schema.object({ prefix: schema.optional(schema.string()) }),
  result: schema.object({
    files: schema.array(
      schema.object({
        path: schema.string(),
        id: schema.optional(schema.string()),
        kind: schema.optional(schema.string()),
      }),
    ),
  }),
  handle: () => ({ files: [] }),
} as const;

test("a declared method whose Schemas say what InspectionMethods does compiles", () => {
  const method: MethodOf<"asset.list"> = defineMethod(list);
  expect(method.id).toBe("asset.list");
});

test("an undeclared method takes its params and result from its Schemas", () => {
  const method = defineMethod({
    ...read,
    id: "game.add",
    params: schema.object({ a: schema.number() }),
    result: schema.number(),
    // @ts-expect-error the params have no b
    handle: ({ a, b = 0 }) => a + b,
  });
  expect(method.id).toBe("game.add");
});

test("drift of a declared method's params is a compile error", () => {
  const drift = [
    // @ts-expect-error requires what a client may leave out
    defineMethod({ ...list, params: schema.object({ prefix: schema.string() }) }),
    // @ts-expect-error takes another type
    defineMethod({ ...list, params: schema.object({ prefix: schema.optional(schema.number()) }) }),
    // @ts-expect-error rejects a param clients may give
    defineMethod({ ...list, params: schema.empty() }),
    defineMethod({
      ...list,
      // @ts-expect-error takes a param no client knows of
      params: schema.object({
        prefix: schema.optional(schema.string()),
        depth: schema.optional(schema.integer()),
      }),
    }),
    // @ts-expect-error takes a wider type than declared
    defineMethod({ ...list, params: schema.object({ prefix: schema.raw<unknown>({}) }) }),
  ];
  expect(drift).toHaveLength(5);
});

test("drift of a declared method's result is a compile error", () => {
  const drift = [
    // @ts-expect-error gives another type
    defineMethod({ ...list, result: schema.object({ paths: schema.array(schema.number()) }) }),
    // @ts-expect-error leaves out what clients read
    defineMethod({ ...list, result: schema.empty() }),
    defineMethod({
      ...list,
      // @ts-expect-error gives what no client knows of
      result: schema.object({
        paths: schema.array(schema.string()),
        total: schema.optional(schema.integer()),
      }),
    }),
    defineMethod({
      ...read,
      id: "app.pause",
      params: schema.empty(),
      // @ts-expect-error differs in what the result holds
      result: schema.object({ frame: schema.string() }),
      handle: () => ({ frame: 0 }),
    }),
  ];
  expect(drift).toHaveLength(4);
});

test("drift nested in a list is a compile error", () => {
  const failed = { path: schema.string(), error: schema.string() };
  const jobs = (extra: object) => ({ ...read, ...extra });
  const method = defineMethod({
    ...read,
    id: "asset.jobs",
    params: schema.empty(),
    // @ts-expect-error each failed item also says how often
    result: schema.object({
      importing: schema.integer(),
      baking: schema.integer(),
      done: schema.integer(),
      failed: schema.array(schema.object({ ...failed, times: schema.optional(schema.integer()) })),
    }),
    handle: () => ({ importing: 0, baking: 0, done: 0, failed: [] }),
  });
  expect(jobs(method)).toMatchObject({ id: "asset.jobs" });
});

test("a handler that gives something other than the declared result is a compile error", () => {
  // @ts-expect-error paths are strings
  const method = defineMethod({ ...list, handle: () => ({ paths: [1] }) });
  expect(method.id).toBe("asset.list");
});

test("a declared method with entirely other params and result is a compile error", () => {
  const method = defineMethod({
    ...read,
    id: "host.dispose_app",
    // @ts-expect-error the params are another method's
    params: schema.object({ x: schema.number() }),
    // @ts-expect-error the result is another method's
    result: schema.object({ y: schema.number() }),
    // @ts-expect-error the result is another method's
    handle: ({ x }) => ({ y: x }),
  });
  expect(method.id).toBe("host.dispose_app");
});
