import { expect, test } from "vitest";
import { componentIcon, entityIcon } from "./icons.ts";

test("an Entity's icon is that of its most telling Component", () => {
  expect(entityIcon(["icicle.Transform", "icicle.MeshRenderer", "icicle.Camera"])).toBe("camera");
  expect(entityIcon(["icicle.MeshRenderer", "icicle.ParticleSystem"])).toBe("vfx");
  expect(entityIcon(["icicle.Skeleton", "icicle.vrm.Model"])).toBe("avatar");
  expect(entityIcon(["icicle.SceneInstance", "icicle.Transform"])).toBe("scene");
  expect(entityIcon(["icicle.SceneInstance", "icicle.Sprite"])).toBe("sprite");
  expect(entityIcon(["icicle.Transform", "game.Spin"])).toBe("entity");
});

test("a Component's icon is the one it gives its Entity; a Transform has its own", () => {
  expect(componentIcon("icicle.ParticleSystem")).toBe("vfx");
  expect(componentIcon("icicle.SceneInstance")).toBe("scene");
  expect(componentIcon("icicle.Transform")).toBe("transform");
  expect(componentIcon("game.Spin")).toBe("component");
});
