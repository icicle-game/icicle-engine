import { expect, test } from "vitest";
import { kindOf } from "./entity-kind.ts";

test("an Entity's kind is the first in the table that any of its Components has", () => {
  expect(kindOf(["icicle.MeshRenderer", "icicle.SceneInstance"])).toBe("scene");
  expect(kindOf(["icicle.Camera", "icicle.MeshRenderer"])).toBe("camera");
  expect(kindOf(["icicle.MeshRenderer", "icicle.SkinnedMesh"])).toBe("mesh");
  expect(kindOf(["icicle.RigidBody2D"])).toBe("body");
});

test("an Entity with no Component of the table is a plain Entity", () => {
  expect(kindOf(["icicle.Transform"])).toBe("entity");
  expect(kindOf(["game.Health"])).toBe("entity");
  expect(kindOf([])).toBe("entity");
});
