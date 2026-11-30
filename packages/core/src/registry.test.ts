import { expect, test } from "vitest";
import {
  AppBuildError,
  type BuildIssue,
  createRegistryBuilder,
  defineKind,
  type RegistryBuilder,
} from "./registry.ts";

interface Widget {
  readonly id: string;
}
const WidgetKind = defineKind<Widget>("test.widget", {
  verbs: ["add", "replace", "disable", "order"],
});

function issuesOf(builder: RegistryBuilder): readonly BuildIssue[] {
  try {
    builder.build();
  } catch (error) {
    if (error instanceof AppBuildError) return error.issues;
    throw error;
  }
  return [];
}

test("added entries are read back per kind in registration order", () => {
  const builder = createRegistryBuilder();
  const b = { id: "game.b" };
  const a = { id: "game.a" };
  builder.add("game", WidgetKind, b);
  builder.add("game", WidgetKind, a);
  const registry = builder.build();
  expect(registry.entry(WidgetKind, "game.b")?.value).toBe(b);
  expect(registry.entry(WidgetKind, "game.c")).toBeUndefined();
  expect(registry.entries(WidgetKind)).toEqual([
    {
      id: "game.b",
      plugin: "game",
      value: b,
      enabled: true,
      overriddenBy: null,
      before: [],
      after: [],
    },
    {
      id: "game.a",
      plugin: "game",
      value: a,
      enabled: true,
      overriddenBy: null,
      before: [],
      after: [],
    },
  ]);
});

test("a Plugin may add only ids in its own Namespace, and ids must be namespace.segment…", () => {
  const builder = createRegistryBuilder();
  builder.add("acme.outline", WidgetKind, { id: "icicle.outline" });
  builder.add("acme.outline", WidgetKind, { id: "acme" });
  builder.add("acme.outline", WidgetKind, { id: "Acme.thing" });
  builder.add("acme.outline", WidgetKind, { id: "acme.bad-name" });
  builder.add("acme.outline", WidgetKind, { id: "acme.outline.Width_2" });
  expect(issuesOf(builder).map((i) => [i.code, i.id])).toEqual([
    ["registry/namespace", "icicle.outline"],
    ["registry/invalid-id", "acme"],
    ["registry/invalid-id", "Acme.thing"],
    ["registry/invalid-id", "acme.bad-name"],
  ]);
});

test("only engine Plugins add ids in the reserved Namespaces of engine method groups", () => {
  const builder = createRegistryBuilder();
  builder.add("icicle.inspect", WidgetKind, { id: "world.query" });
  builder.add("acme.tools", WidgetKind, { id: "world.cheat" });
  expect(issuesOf(builder).map((i) => [i.code, i.id])).toEqual([
    ["registry/namespace", "world.cheat"],
  ]);
});

test("adding an id twice fails the build with one issue per duplicate, all collected at once", () => {
  const builder = createRegistryBuilder();
  builder.add("game", WidgetKind, { id: "game.a" });
  builder.add("game.extra", WidgetKind, { id: "game.a" });
  builder.add("game", WidgetKind, { id: "game.b" });
  builder.add("game", WidgetKind, { id: "game.b" });
  expect(issuesOf(builder)).toEqual([
    expect.objectContaining({
      code: "registry/duplicate-id",
      kind: "test.widget",
      id: "game.a",
      plugins: ["game", "game.extra"],
    }),
    expect.objectContaining({
      code: "registry/duplicate-id",
      id: "game.b",
      plugins: ["game", "game"],
    }),
  ]);
});

test("Plugins from two copies of the engine fail the build with one issue that says so, not one per entry", () => {
  const builder = createRegistryBuilder();
  const other = defineKind<Widget>("test.widget", { verbs: ["add", "order"] });
  builder.add("game", WidgetKind, { id: "game.a" });
  builder.add("bundled", other, { id: "bundled.b" });
  builder.order("bundled", other, "bundled.b", { after: ["game.a"] });
  expect(issuesOf(builder)).toEqual([
    expect.objectContaining({
      code: "registry/two-engines",
      kind: "test.widget",
      plugins: ["game", "bundled"],
      message: expect.stringContaining("two copies"),
    }),
  ]);
});

const cull = { id: "icicle.cull" };
const hiz = { id: "acme.hiz" };
const gpuCull = { id: "foo.gpuCull" };
const mine = { id: "game.cull" };

test("the outer Plugin's Override wins, whatever order the Overrides were recorded in", () => {
  // game requires acme.mid, which requires acme.hiz: game is outer to acme.hiz.
  const builder = createRegistryBuilder({
    requires: { game: ["acme.mid"], "acme.mid": ["acme.hiz"], "acme.hiz": ["icicle.render"] },
  });
  builder.replace("game", WidgetKind, "icicle.cull", mine);
  builder.replace("acme.hiz", WidgetKind, "icicle.cull", hiz);
  builder.add("icicle.render", WidgetKind, cull);
  const [entry] = builder.build().entries(WidgetKind);
  expect(entry).toMatchObject({ plugin: "icicle.render", value: mine, overriddenBy: "game" });
});

test("a disabled entry stays in the Registry, marked disabled by its Plugin", () => {
  const builder = createRegistryBuilder();
  builder.add("icicle.render", WidgetKind, cull);
  builder.disable("game", WidgetKind, "icicle.cull");
  const [entry] = builder.build().entries(WidgetKind);
  expect(entry).toMatchObject({ value: cull, enabled: false, overriddenBy: "game" });
});

test("different Overrides from Plugins that do not require each other conflict until an outer Plugin decides", () => {
  const peers = (requires: Readonly<Record<string, readonly string[]>>): RegistryBuilder => {
    const builder = createRegistryBuilder({ requires });
    builder.add("icicle.render", WidgetKind, cull);
    builder.replace("acme.hiz", WidgetKind, "icicle.cull", hiz);
    builder.replace("foo.gpuCull", WidgetKind, "icicle.cull", gpuCull);
    return builder;
  };
  expect(issuesOf(peers({}))).toEqual([
    {
      code: "registry/override-conflict",
      kind: "test.widget",
      id: "icicle.cull",
      plugins: ["acme.hiz", "foo.gpuCull"],
      message:
        'test.widget "icicle.cull" is overridden differently by "acme.hiz" and "foo.gpuCull", and neither requires the other.',
      hint: "Override it again in a Plugin that requires both (for example the Game), or make one require the other.",
    },
  ]);
  const decided = peers({ game: ["acme.hiz", "foo.gpuCull"] });
  decided.replace("game", WidgetKind, "icicle.cull", mine);
  expect(decided.build().entries(WidgetKind)[0]?.value).toBe(mine);
});

test("peers making the same Override do not conflict", () => {
  const builder = createRegistryBuilder();
  builder.add("icicle.render", WidgetKind, cull);
  builder.disable("acme.hiz", WidgetKind, "icicle.cull");
  builder.disable("foo.gpuCull", WidgetKind, "icicle.cull");
  expect(builder.build().entries(WidgetKind)[0]?.enabled).toBe(false);
});

test("overriding an id that is not registered fails, suggesting the closest registered id", () => {
  const builder = createRegistryBuilder();
  builder.add("icicle.render", WidgetKind, { id: "icicle.transform" });
  builder.add("icicle.render", WidgetKind, { id: "icicle.tonemap" });
  builder.disable("game", WidgetKind, "icicle.transfrom");
  expect(issuesOf(builder)).toEqual([
    {
      code: "registry/unknown-id",
      kind: "test.widget",
      id: "icicle.transfrom",
      plugins: ["game"],
      message: 'Plugin "game" disables test.widget "icicle.transfrom", which is not registered.',
      hint: 'Did you mean "icicle.transform"?',
    },
  ]);
});

test("before/after anchors from any Plugin accumulate on the entry; unknown anchors fail", () => {
  const builder = createRegistryBuilder();
  for (const id of ["icicle.move", "icicle.transform", "icicle.render"]) {
    builder.add("icicle.core", WidgetKind, { id });
  }
  builder.order("game", WidgetKind, "icicle.move", { before: ["icicle.render"] });
  builder.order("acme.ik", WidgetKind, "icicle.move", { after: ["icicle.transform"] });
  expect(builder.build().entries(WidgetKind)[0]).toMatchObject({
    before: ["icicle.render"],
    after: ["icicle.transform"],
  });

  builder.order("game", WidgetKind, "icicle.move", { after: ["icicle.transfrom"] });
  expect(issuesOf(builder)).toEqual([
    {
      code: "registry/unknown-id",
      kind: "test.widget",
      id: "icicle.transfrom",
      plugins: ["game"],
      message:
        'Plugin "game" orders test.widget "icicle.move" after "icicle.transfrom", which is not registered.',
      hint: 'Did you mean "icicle.transform"?',
    },
  ]);
});

test("a kind allows only the verbs it declares", () => {
  const DataKind = defineKind<Widget>("test.data", { verbs: ["add"] });
  const builder = createRegistryBuilder();
  builder.add("icicle.core", DataKind, { id: "icicle.Transform" });
  builder.replace("game", DataKind, "icicle.Transform", { id: "game.Transform" });
  builder.disable("game.x", DataKind, "icicle.Transform");
  builder.order("game", DataKind, "icicle.Transform", { after: [] });
  expect(issuesOf(builder)).toEqual(
    ["replace", "disable", "order"].map((verb) =>
      expect.objectContaining({
        code: "registry/verb-not-allowed",
        message: expect.stringContaining(`cannot ${verb} test.data "icicle.Transform"`),
      }),
    ),
  );
});

test("a kind rejects invalid entries and replacements that break its contract", () => {
  interface Feature {
    readonly id: string;
    readonly publishes: readonly string[];
  }
  const FeatureKind = defineKind<Feature>("test.feature", {
    verbs: ["add", "replace"],
    check: (f) => (f.publishes.length > 0 ? undefined : "it publishes nothing"),
    checkReplace: (old, next) => {
      const missing = old.publishes.find((p) => !next.publishes.includes(p));
      return missing && `it does not publish "${missing}"`;
    },
  });
  const builder = createRegistryBuilder();
  builder.add("icicle.render", FeatureKind, { id: "icicle.opaque", publishes: ["icicle.color"] });
  builder.add("icicle.render", FeatureKind, { id: "icicle.empty", publishes: [] });
  builder.replace("acme.cheap", FeatureKind, "icicle.opaque", { id: "acme.cheap", publishes: [] });
  expect(issuesOf(builder)).toEqual([
    expect.objectContaining({
      code: "registry/invalid-entry",
      id: "icicle.empty",
      plugins: ["icicle.render"],
      message:
        'test.feature "icicle.empty" (Plugin "icicle.render") is invalid: it publishes nothing.',
    }),
    expect.objectContaining({
      code: "registry/contract",
      id: "icicle.opaque",
      plugins: ["acme.cheap"],
      message:
        'Plugin "acme.cheap" cannot replace test.feature "icicle.opaque": it does not publish "icicle.color".',
    }),
  ]);
});

test("one Plugin overriding the same entry twice is a conflict", () => {
  const builder = createRegistryBuilder();
  builder.add("icicle.render", WidgetKind, cull);
  builder.replace("game", WidgetKind, "icicle.cull", mine);
  builder.disable("game", WidgetKind, "icicle.cull");
  expect(issuesOf(builder)).toMatchObject([
    { code: "registry/override-conflict", plugins: ["game", "game"] },
  ]);
});
