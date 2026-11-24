import { expect, test } from "vitest";
import type { JsonObject, JsonValue } from "./protocol-client.ts";
import { parseDocument, parseToml, TomlSyntaxError, TomlValueError, tomlText } from "./toml.ts";

const f32: JsonObject = { type: "number" };
const vec = (n: number): JsonObject => ({ type: "array", items: f32, minItems: n });
const leaf: JsonObject = { type: ["string", "null"] };
const sceneSchema: JsonObject = {
  properties: {
    format: {},
    components: { type: "object" },
    resourceVersions: { type: "object" },
    resources: {
      type: "object",
      properties: {
        "icicle.Rng": { type: "object", properties: { state: { type: "integer" } } },
      },
    },
    entities: {
      type: "array",
      items: {
        type: "object",
        properties: {
          id: { type: "string" },
          components: {
            type: "object",
            properties: {
              "icicle.AnimationPlayer": {
                type: "object",
                properties: { clip: { type: "array", items: leaf }, weight: vec(4) },
              },
              "icicle.Camera": {
                type: "object",
                properties: { path: {}, clearColor: vec(4), order: { type: "integer" } },
              },
              "icicle.LookAt": { type: "object", properties: { target: leaf, up: vec(3) } },
              "icicle.MeshRenderer": {
                type: "object",
                properties: {
                  mesh: leaf,
                  material: { anyOf: [leaf, { type: "object" }] },
                },
              },
              "icicle.Transform": {
                type: "object",
                properties: { translation: vec(3), rotation: vec(4), scale: vec(3) },
              },
            },
          },
        },
      },
    },
  },
};
const scene: JsonObject = {
  format: "icicle.scene@1",
  components: {
    "icicle.AnimationPlayer": 1,
    "icicle.Camera": 1,
    "icicle.LookAt": 1,
    "icicle.MeshRenderer": 1,
    "icicle.Transform": 1,
  },
  resourceVersions: { "icicle.Rng": 1 },
  resources: { "icicle.Rng": { state: 7 } },
  entities: [
    {
      id: "camera",
      components: {
        "icicle.Camera": { path: "icicle.forwardPlus", clearColor: [0.42, 0.6, 0.85, 1], order: 1 },
        "icicle.Transform": { translation: [0, 3.2, 7.5], rotation: [-0.154233, 0, 0, 0.988034] },
      },
    },
    { id: "empty", components: {} },
    {
      id: "dancer",
      components: {
        "icicle.AnimationPlayer": {
          clip: ["icicle.animationClip:models/dancer.glb#animation/Sway", null, null, null],
          weight: [1, 0, 0, 0],
        },
        "icicle.LookAt": { target: null, up: [-0, 1, 0] },
        "icicle.Transform": { translation: [1.25, 0, 1.5] },
      },
    },
    {
      id: "crate",
      components: {
        "icicle.MeshRenderer": {
          mesh: "icicle.mesh:models/props.glb#mesh/Box",
          material: { shadingModel: "icicle.pbr@1", params: { baseColorFactor: [1, 0.5, 0.5, 1] } },
        },
      },
    },
  ],
};
const sceneToml = `format = "icicle.scene@1"

[components]
"icicle.AnimationPlayer" = 1
"icicle.Camera" = 1
"icicle.LookAt" = 1
"icicle.MeshRenderer" = 1
"icicle.Transform" = 1

[resourceVersions]
"icicle.Rng" = 1

[resources."icicle.Rng"]
state = 7

[[entities]]
id = "camera"

[entities.components."icicle.Camera"]
path = "icicle.forwardPlus"
clearColor = [0.42, 0.6, 0.85, 1.0]
order = 1

[entities.components."icicle.Transform"]
translation = [0.0, 3.2, 7.5]
rotation = [-0.154233, 0.0, 0.0, 0.988034]

[[entities]]
id = "empty"

[entities.components]

[[entities]]
id = "dancer"

[entities.components."icicle.AnimationPlayer"]
clip = ["icicle.animationClip:models/dancer.glb#animation/Sway", "", "", ""]
weight = [1.0, 0.0, 0.0, 0.0]

[entities.components."icicle.LookAt"]
up = [-0.0, 1.0, 0.0]

[entities.components."icicle.Transform"]
translation = [1.25, 0.0, 1.5]

[[entities]]
id = "crate"

[entities.components."icicle.MeshRenderer"]
mesh = "icicle.mesh:models/props.glb#mesh/Box"

[entities.components."icicle.MeshRenderer".material]
shadingModel = "icicle.pbr@1"

[entities.components."icicle.MeshRenderer".material.params]
baseColorFactor = [1, 0.5, 0.5, 1]
`;

test("a Scene is written as tables per entity and Component, typed by its schema", () => {
  expect(tomlText(scene, sceneSchema)).toBe(sceneToml);
});

const runSchema: JsonObject = {
  properties: {
    format: { type: "string" },
    steps: {
      type: "array",
      items: {
        type: "object",
        properties: {
          frame: { type: "integer" },
          call: { type: "string" },
          params: { type: "object" },
          expect: {},
        },
      },
    },
  },
};
const runScript: JsonObject = {
  format: "icicle.run@1",
  steps: [
    {
      frame: 0,
      call: "world.get_components",
      params: { entity: "crate-2", components: ["icicle.Transform"] },
      expect: {
        components: {
          "icicle.Transform": {
            translation: [{ $gte: -100 }, { $approx: [3.5, 0.001] }, { $gte: -100 }],
          },
        },
      },
    },
    {
      frame: 120,
      call: "render.graph_snapshot",
      expect: {
        views: [{ path: "icicle.forwardPlus" }],
        passes: [
          { id: "frame/deform", culled: { $null: true }, dispatches: 1 },
          { id: "camera-0/shadow", culled: { $null: true }, draws: { $lte: 2 } },
        ],
      },
    },
  ],
};
const runToml = `format = "icicle.run@1"

[[steps]]
frame = 0
call = "world.get_components"

[steps.params]
entity = "crate-2"
components = ["icicle.Transform"]

[steps.expect.components."icicle.Transform"]
translation = [{ "$gte" = -100 }, { "$approx" = [3.5, 0.001] }, { "$gte" = -100 }]

[[steps]]
frame = 120
call = "render.graph_snapshot"

[steps.expect]
views = [
  { path = "icicle.forwardPlus" },
]
passes = [
  { id = "frame/deform", culled = { "$null" = true }, dispatches = 1 },
  { id = "camera-0/shadow", culled = { "$null" = true }, draws = { "$lte" = 2 } },
]
`;

test("a Run Script's steps are tables, operators inline tables, arrays of tables one per line", () => {
  expect(tomlText(runScript, runSchema)).toBe(runToml);
});

const material: JsonObject = {
  shadingModel: "icicle.unlit@1",
  params: { baseColorFactor: [1, 0.95, 0.6, 1] },
  renderState: { alphaMode: "mask" },
};
const materialSchema: JsonObject = {
  properties: {
    shadingModel: { type: "string" },
    params: { type: "object", properties: { baseColorFactor: vec(4) } },
    renderState: { type: "object" },
  },
};
const edges: JsonObject = {
  floats: [-0, 1e-7, 1e21, 0.1, Number.NaN, Number.POSITIVE_INFINITY, Number.NEGATIVE_INFINITY],
  ints: [0, -3, 1e20, 2 ** 53],
  emptyTable: {},
  emptyArray: [],
  emptyInline: [{}, []],
  "": "empty key",
  "a.b": "dotted key",
  $gte: { $lte: 1, $null: true },
  "with space": { $in: ["x"] },
  tables: [{ a: 1 }, { b: { c: [] } }],
};
const edgesSchema: JsonObject = {
  properties: {
    floats: { type: "array", items: f32 },
    tables: { type: "array", items: { type: "object" } },
  },
};

test.each([
  ["Scene", sceneToml, sceneSchema, scene],
  ["Run Script", runToml, runSchema, runScript],
  ["Material", undefined, materialSchema, material],
  ["edge values", undefined, edgesSchema, edges],
] as const)("a %s reads back from its text as the same values", (_, text, schema, doc) => {
  const written = tomlText(doc, schema);
  if (text !== undefined) expect(written).toBe(text);
  expect(written).not.toMatch(/\{\n/);
  const expected = doc === scene ? withoutNulls(scene) : doc;
  expect(parseToml(written)).toEqual(expected);
});

// The null convention: members are left out, holes in Entity and Asset arrays become "".
function withoutNulls(v: JsonValue): JsonValue {
  if (Array.isArray(v)) return v.map((x: JsonValue) => (x === null ? "" : withoutNulls(x)));
  if (typeof v !== "object" || v === null) return v;
  return Object.fromEntries(
    Object.entries(v)
      .filter(([, x]) => x !== null)
      .map(([k, x]) => [k, withoutNulls(x)]),
  );
}

test("-0 reads back as -0", () => {
  const back = parseToml(tomlText({ x: -0, v: [-0] }, { properties: { v: vec(1) } }));
  expect(Object.is(back.x, -0)).toBe(true);
  expect(Object.is((back.v as number[])[0], -0)).toBe(true);
});

test("a number is a float where the schema says number, an integer where it says integer, else by value", () => {
  const schema: JsonObject = {
    properties: { f: { type: "number" }, i: { type: "integer" }, s: { type: ["number", "null"] } },
  };
  expect(tomlText({ f: 1, i: 1, s: 2, n: 1, h: 0.5, big: 1e20 }, schema)).toBe(
    "f = 1.0\ni = 1\ns = 2.0\nn = 1\nh = 0.5\nbig = 100000000000000000000.0\n",
  );
});

test("anyOf / oneOf type a value by the first branch that takes it, additionalProperties every other key", () => {
  const schema: JsonObject = {
    properties: {
      a: { anyOf: [{ type: "string" }, { type: "number" }, { type: "integer" }] },
      o: { oneOf: [{ type: "integer" }, { type: "number" }] },
      m: { type: "object", properties: { i: { type: "integer" } }, additionalProperties: f32 },
    },
  };
  expect(tomlText({ a: 1, o: 1, m: { i: 2, x: 3 } }, schema)).toBe(
    "a = 1.0\no = 1\n\n[m]\ni = 2\nx = 3.0\n",
  );
});

test("a table member whose keys all start with $ is an inline table, not a header", () => {
  expect(tomlText({ culled: { $null: true }, t: { $a: 1, b: 2 } })).toBe(
    'culled = { "$null" = true }\n\n[t]\n"$a" = 1\nb = 2\n',
  );
});

test("keys follow the schema's declared order, then the object's own order", () => {
  const schema: JsonObject = { properties: { a: {}, b: {}, t: {} } };
  expect(tomlText({ z: 1, t: { y: 1 }, b: 2, y: 3, a: 4 }, schema)).toBe(
    "a = 4\nb = 2\nz = 1\ny = 3\n\n[t]\ny = 1\n",
  );
});

test("strings escape only quote, backslash and control characters", () => {
  expect(tomlText({ s: '\u0000\u0001\b\t\n\f\r\u001f\u007f"\\中 é' })).toBe(
    's = "\\u0000\\u0001\\b\\t\\n\\f\\r\\u001F\\u007F\\"\\\\中 é"\n',
  );
  const all = Array.from({ length: 0x80 }, (_, c) => String.fromCharCode(c)).join("");
  expect(parseToml(tomlText({ [all]: all }))).toEqual({ [all]: all });
});

test("a lone surrogate throws a TomlValueError at its path", () => {
  const error = thrown(() => tomlText({ a: { b: ["ok", "x\ud800"] } }));
  expect(error).toBeInstanceOf(TomlValueError);
  expect(error).toBeInstanceOf(RangeError);
  expect(error).toMatchObject({ path: "a.b[1]" });
  expect(thrown(() => tomlText({ a: { "\udc00": 1 } }))).toMatchObject({ path: "a.\udc00" });
});

test("null in an array is written as an empty string only where the item schema takes string and null", () => {
  const items: JsonObject = { type: "array", items: { type: ["string", "null"] } };
  const schema: JsonObject = { properties: { refs: items, gone: items } };
  expect(tomlText({ refs: ["a", null], gone: null }, schema)).toBe('refs = ["a", ""]\n');
  const error = thrown(() =>
    tomlText({ entities: [{ components: { "game.Foo": { items: [1, null] } } }] }),
  );
  expect(error).toBeInstanceOf(TomlValueError);
  expect(error).toMatchObject({ path: "entities[0].components.game.Foo.items[1]" });
});

const thrown = (f: () => unknown): unknown => {
  try {
    f();
  } catch (e) {
    return e;
  }
  throw new Error("did not throw");
};

test("a TOML syntax error carries its line and column", () => {
  const error = thrown(() => parseToml("a = 1\nx = [1, 2"));
  expect(error).toBeInstanceOf(TomlSyntaxError);
  expect(error).toBeInstanceOf(SyntaxError);
  expect(error).toMatchObject({
    line: 2,
    column: 10,
    message: "line 2, column 10: expected comma or end of structure",
  });
});

test("TOML 1.1 is read: multi-line inline tables, trailing commas and \\e", () => {
  expect(parseToml('a = {\n  b = 1,\n}\nc = "\\e"\n')).toEqual({ a: { b: 1 }, c: "\u001b" });
});

test("parsed tables have no prototype, so keys like toString are plain data", () => {
  const doc = parseToml('toString = 1\n[t]\nu = { v = 1 }\n[[e]]\nconstructor = "x"\n');
  expect(doc.toString).toBe(1);
  expect(Object.getPrototypeOf(doc)).toBe(null);
  expect(Object.getPrototypeOf(doc.t)).toBe(null);
  expect(Object.getPrototypeOf((doc.t as JsonObject).u)).toBe(null);
  expect(Object.getPrototypeOf((doc.e as JsonObject[])[0])).toBe(null);
  expect("hasOwnProperty" in doc).toBe(false);
});

test("a document starting with { after whitespace is read as JSON, anything else as TOML", () => {
  expect(parseDocument(' \n {"a": 1, "n": null}')).toEqual({ a: 1, n: null });
  expect(parseDocument("a = 1")).toEqual({ a: 1 });
  expect(() => parseDocument('{"a": }')).toThrow(SyntaxError);
  expect(thrown(() => parseDocument("a = "))).toBeInstanceOf(TomlSyntaxError);
});
