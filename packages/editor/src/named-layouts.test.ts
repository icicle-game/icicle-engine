import type { Optional } from "@icicle-engine/core/protocol-client";
import { parse } from "smol-toml";
import { expect, test, vi } from "vitest";
import { serializeLayout } from "./layout.ts";
import { layoutName, namedLayouts } from "./named-layouts.ts";
import { type UserFileStore, userFiles } from "./user-files.ts";

function setUp(layouts?: string) {
  const files: { "layouts.toml"?: Optional<string> } = { "layouts.toml": layouts };
  const store: UserFileStore = {
    load: async (name) => (name === "layouts.toml" ? files["layouts.toml"] : undefined),
    save: async (_name, text) => {
      files["layouts.toml"] = text;
    },
  };
  return { files, named: namedLayouts(userFiles(store, vi.fn())) };
}

/** A Layout file's text, told apart by its dock's id. */
const layout = (id: string) =>
  serializeLayout(["viewport"], {
    grid: {
      root: { type: "branch", data: [] },
      height: 1,
      width: 1,
      orientation: "HORIZONTAL" as never,
    },
    panels: { viewport: { id, contentComponent: "viewport" } },
  });

test("a Layout saved under a name is kept in layouts.toml as the Layout file with that name; the same name again replaces it", async () => {
  const { files, named } = setUp();
  await named.save("动画", layout("a"));
  await named.save("Modeling", layout("b"));
  await named.save("动画", layout("c"));
  const kept = parse(files["layouts.toml"] ?? "") as { layouts: Record<string, unknown>[] };
  expect(kept.layouts.map((l) => [l.name, l.version])).toEqual([
    ["动画", 2],
    ["Modeling", 2],
  ]);
  expect(named.names()).toEqual(["动画", "Modeling"]);
  expect(parse(named.get("动画") ?? "")).toEqual({ name: "动画", ...parse(layout("c")) });
});

test("names come from layouts.toml in its order, leaving out entries without one", async () => {
  const { named } = setUp(
    'layouts = [{ name = "B", version = 2 }, { version = 2 }, "x", { name = "A", version = 9 }]\n',
  );
  await named.load();
  expect(named.names()).toEqual(["B", "A"]);
  expect(named.get("C")).toBeUndefined();
});

test("deleting a Layout removes it alone, and what the file holds besides stays", async () => {
  const { files, named } = setUp('layouts = [{ name = "B" }, "x", { name = "A" }]\nother = 1\n');
  await named.remove("B");
  expect(parse(files["layouts.toml"] ?? "")).toEqual({ layouts: ["x", { name: "A" }], other: 1 });
  expect(named.names()).toEqual(["A"]);
});

test("a name is trimmed, and must be 1 to 64 characters", () => {
  expect(layoutName("  动画 ")).toBe("动画");
  expect(layoutName("   ")).toBeUndefined();
  expect(layoutName("a".repeat(64))).toBe("a".repeat(64));
  expect(layoutName("a".repeat(65))).toBeUndefined();
});
