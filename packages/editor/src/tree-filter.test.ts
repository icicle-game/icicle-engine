import { expect, test } from "vitest";
import { matches, parseFilter, toggleWord } from "./tree-filter.ts";

const entity = (name: string, ...components: string[]) => ({ name, components });
const keeps = (query: string, e: { name: string; components: readonly string[] }) => {
  const filter = parseFilter(query);
  return filter === undefined || matches(filter, e);
};

test("t: keeps an Entity with a Component whose name has the text at the start of a segment", () => {
  expect(keeps("t:cam", entity("eye", "icicle.Camera"))).toBe(true);
  expect(keeps("t:joint", entity("hip", "icicle.Joint"))).toBe(true);
  expect(keeps("t:joint", entity("hair", "icicle.vrm.SpringJoint"))).toBe(false);
  expect(keeps("t:vrm", entity("avatar", "icicle.vrm.Model"))).toBe(true);
  expect(keeps("t:icicle.camera", entity("eye", "icicle.Camera"))).toBe(true);
});

test("-t: keeps an Entity without such a Component", () => {
  expect(keeps("-t:MeshRenderer", entity("crate", "icicle.MeshRenderer"))).toBe(false);
  expect(keeps("-t:MeshRenderer", entity("eye", "icicle.Camera"))).toBe(true);
});

test("every word must hold: the rest of the query is part of the Entity's name", () => {
  expect(keeps("crate t:mesh", entity("big-crate", "icicle.MeshRenderer"))).toBe(true);
  expect(keeps("crate t:mesh", entity("big-crate", "icicle.Camera"))).toBe(false);
  expect(keeps("crate t:mesh", entity("barrel", "icicle.MeshRenderer"))).toBe(false);
  expect(keeps("big  crate", entity("Big Crate"))).toBe(true);
});

test("a t: with nothing after it is no filter, and the prefix takes any case", () => {
  expect(parseFilter("t:")).toBeUndefined();
  expect(parseFilter(" -t: ")).toBeUndefined();
  expect(keeps("T:Camera", entity("eye", "icicle.Camera"))).toBe(true);
  expect(keeps("T:Camera", entity("crate", "icicle.MeshRenderer"))).toBe(false);
});

test("toggling a word adds it to the query, or takes it out in any case", () => {
  expect(toggleWord("", "t:Camera")).toBe("t:Camera");
  expect(toggleWord("crate", "t:Camera")).toBe("crate t:Camera");
  expect(toggleWord("crate t:camera", "t:Camera")).toBe("crate");
  expect(toggleWord("t:Camera crate", "t:Camera")).toBe("crate");
});
