import { expect, test } from "vitest";
import { IcicleError } from "./protocol-client.ts";
import { invalidParams, unknownMethod, unknownName } from "./protocol-error.ts";

test("invalidParams names the param, or the params themselves, and ends with one period", () => {
  const error = invalidParams("ops[0].components", "must be an object", { hint: "Like {}." });
  expect(error).toBeInstanceOf(IcicleError);
  expect(error).toMatchObject({
    kind: "icicle.invalid_params",
    code: -32602,
    message: 'Invalid params: "ops[0].components" must be an object.',
    path: "ops[0].components",
    hint: "Like {}.",
  });
  expect(invalidParams("", "must give a scene").message).toBe(
    "Invalid params: params must give a scene.",
  );
  expect(invalidParams("ref", "is invalid: No such kind.").message).toBe(
    'Invalid params: "ref" is invalid: No such kind.',
  );
});

test("unknownName gives the param and the known names close to it", () => {
  expect(
    unknownName("Component", "game.Helth", ["game.Health", "game.Poison"], "components[1]"),
  ).toMatchObject({
    kind: "icicle.unknown_name",
    code: -32001,
    message: 'There is no Component "game.Helth".',
    path: "components[1]",
    candidates: ["game.Health"],
  });
  const known = new Map([["main", 1]]);
  expect(unknownName("App", "play", known.keys(), "appId", { candidates: ["main"] })).toMatchObject(
    { candidates: ["main"] },
  );
});

test("unknownMethod gives the close methods", () => {
  expect(unknownMethod("world.chnages", ["world.changes"], { path: "method" })).toMatchObject({
    kind: "icicle.method_not_found",
    code: -32601,
    path: "method",
    candidates: ["world.changes"],
    hint: "Call rpc.discover to list every method.",
  });
});
