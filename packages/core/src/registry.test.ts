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
