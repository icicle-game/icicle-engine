import type { JsonObject } from "@icicle-engine/core/protocol-client";
import { expect, test } from "vitest";
import { addChoices, requiredBy } from "./add-component.ts";

/** A Component's schema as `registry.schema` gives it. */
const schema = (
  plugin: string,
  meta: { requires?: string[]; derived?: boolean; object?: boolean } = {},
): JsonObject => ({
  type: "object",
  properties: {},
  "x-icicle": { plugin, requires: [], derived: false, object: false, ...meta },
});

const schemas: Record<string, JsonObject> = {
  "icicle.Transform": schema("icicle.transform", { requires: ["icicle.GlobalTransform"] }),
  "icicle.GlobalTransform": schema("icicle.transform", { derived: true }),
  "icicle.ChildOf": schema("icicle.transform"),
  "icicle.Visibility": schema("icicle.render"),
  "icicle.InheritedVisibility": schema("icicle.render", { derived: true }),
  "icicle.MeshRenderer": schema("icicle.render", {
    requires: ["icicle.Transform", "icicle.InheritedVisibility"],
  }),
  "icicle.Camera": schema("icicle.render", { requires: ["icicle.Transform"] }),
  "icicle.Collider": schema("icicle.physics"),
  "icicle.RigidBody": schema("icicle.physics"),
  "icicle.MeshCollider": schema("icicle.physics", { object: true }),
  "game.Spin": schema("game"),
};

const ids = (groups: ReturnType<typeof addChoices>) =>
  groups.map((g) => [g.plugin, g.choices.map((c) => c.id)]);

test("with nothing typed the choices are grouped by Plugin, each sorted by name", () => {
  expect(ids(addChoices(schemas, [[]], ""))).toEqual([
    ["game", ["game.Spin"]],
    ["icicle.physics", ["icicle.Collider", "icicle.RigidBody"]],
    ["icicle.render", ["icicle.Camera", "icicle.MeshRenderer", "icicle.Visibility"]],
    ["icicle.transform", ["icicle.ChildOf", "icicle.Transform"]],
  ]);
});

test("derived, Object and Components every target already has are left out", () => {
  const groups = addChoices(
    schemas,
    [
      ["icicle.Transform", "icicle.Collider"],
      ["icicle.Transform", "game.Spin"],
    ],
    "",
  );
  const all = groups.flatMap((g) => g.choices.map((c) => c.id));
  expect(all).not.toContain("icicle.Transform");
  expect(all).toContain("icicle.Collider");
  expect(all).toContain("game.Spin");
  expect(all).not.toContain("icicle.GlobalTransform");
  expect(all).not.toContain("icicle.MeshCollider");
});

test("each typed word must be in the id or the Plugin; names starting with the first word lead", () => {
  expect(ids(addChoices(schemas, [[]], "col phy"))).toEqual([[undefined, ["icicle.Collider"]]]);
  expect(ids(addChoices(schemas, [[]], " CAM "))).toEqual([[undefined, ["icicle.Camera"]]]);
  // "Transform" starts with "tr"; "icicle.ChildOf" holds it only in its Plugin's name.
  expect(ids(addChoices(schemas, [[]], "tr"))).toEqual([
    [undefined, ["icicle.Transform", "icicle.ChildOf"]],
  ]);
  expect(addChoices(schemas, [[]], "nothing like it")).toEqual([]);
});

test("a choice names the Components it requires, even indirectly, that some target lacks", () => {
  const choice = (targets: string[][]) =>
    addChoices(schemas, targets, "mesh")[0]?.choices.find((c) => c.id === "icicle.MeshRenderer");
  expect(choice([[]])).toMatchObject({
    short: "MeshRenderer",
    plugin: "icicle.render",
    alsoAdds: ["Transform", "InheritedVisibility", "GlobalTransform"],
  });
  expect(
    choice([["icicle.Transform", "icicle.GlobalTransform", "icicle.InheritedVisibility"]])
      ?.alsoAdds,
  ).toEqual([]);
  expect(
    choice([
      ["icicle.Transform", "icicle.GlobalTransform", "icicle.InheritedVisibility"],
      ["icicle.Transform", "icicle.GlobalTransform"],
    ])?.alsoAdds,
  ).toEqual(["InheritedVisibility"]);
});

test("a Component is required by the others on the Entity that require it", () => {
  const on = ["icicle.Transform", "icicle.GlobalTransform", "icicle.MeshRenderer", "icicle.Camera"];
  expect(requiredBy(schemas, on, "icicle.Transform")).toEqual([
    "icicle.MeshRenderer",
    "icicle.Camera",
  ]);
  expect(requiredBy(schemas, on, "icicle.Camera")).toEqual([]);
});
