import {
  asset,
  defineComponent,
  enumOf,
  f32,
  fixedString,
  i32,
  jsonSchema,
  Transform,
  vec3f,
  vec4f,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { MIXED } from "../fields/fields.ts";
import { componentTitle, eulerOf, humanize, merged, quaternionOf, schemaFields } from "./schema.ts";

test("a key reads as Title Case words, and a Component id as its name without the namespace", () => {
  expect(humanize("castShadows")).toBe("Cast Shadows");
  expect(humanize("max_steps")).toBe("Max Steps");
  expect(humanize("speed")).toBe("Speed");
  expect(componentTitle("icicle.MeshRenderer")).toBe("Mesh Renderer");
  expect(componentTitle("game.Spin")).toBe("Spin");
});

test("each field of a Component Schema becomes a field of the kind its schema and Field Hints say", () => {
  const Sample = defineComponent("game.Sample", {
    speed: f32.unit("m/s").slider({ min: 0, max: 10, step: 0.5 }),
    count: i32,
    axis: vec3f.default([0, 1, 0]),
    tint: vec4f.color(),
    mode: enumOf("walk", "run"),
    title: fixedString(16),
    mesh: asset("icicle.mesh"),
  });
  const fields = schemaFields(jsonSchema(Sample));
  expect(fields.map((f) => [f.key, f.label, f.shape.kind])).toEqual([
    ["speed", "Speed", "number"],
    ["count", "Count", "number"],
    ["axis", "Axis", "vector"],
    ["tint", "Tint", "color"],
    ["mode", "Mode", "enum"],
    ["title", "Title", "string"],
    ["mesh", "Mesh", "asset"],
  ]);
  expect(fields[0]?.shape).toEqual({
    kind: "number",
    spec: { unit: "m/s", softMin: 0, softMax: 10, step: 0.5 },
  });
  expect(fields[1]?.shape).toMatchObject({ spec: { integer: true } });
  expect(fields[2]).toMatchObject({ default: [0, 1, 0], shape: { size: 3 } });
  expect(fields[4]?.shape).toEqual({ kind: "enum", options: ["walk", "run"] });
  expect(fields[6]?.shape).toEqual({ kind: "asset", assetKind: "icicle.mesh" });
});

test("the Transform shows Position in meters, its rotation as Euler degrees and Scale", () => {
  const fields = schemaFields(jsonSchema(Transform));
  expect(fields.map((f) => [f.label, f.shape.kind])).toEqual([
    ["Position", "vector"],
    ["Rotation", "rotation"],
    ["Scale", "vector"],
  ]);
  expect(fields[0]?.shape).toMatchObject({ spec: { unit: "m" } });
  expect(fields[2]?.default).toEqual([1, 1, 1]);
});

test("a quaternion reads as Euler degrees about X, Y and Z, and back", () => {
  const half = Math.SQRT1_2;
  const [s, c] = [Math.sin(Math.PI / 8), Math.cos(Math.PI / 8)];
  const rounded = (q: readonly number[]) => eulerOf(q).map((v) => Math.round(v * 1000) / 1000 + 0);
  expect(eulerOf([0, 0, 0, 1])).toEqual([0, 0, 0]);
  expect(rounded([0, s, 0, c])).toEqual([0, 45, 0]);
  expect(rounded([half, 0, 0, half])).toEqual([90, 0, 0]);
  expect(rounded(quaternionOf([30, -45, 60]))).toEqual([30, -45, 60]);
});

test("values of several Entities merge to the shared value, or a mixed one per vector component", () => {
  expect(merged([0.5, 0.5])).toBe(0.5);
  expect(merged([0.5, 2])).toBe(MIXED);
  expect(
    merged([
      [0, 1, 2],
      [0, 5, 2],
    ]),
  ).toEqual([0, MIXED, 2]);
  expect(merged(["a", "a"])).toBe("a");
});
