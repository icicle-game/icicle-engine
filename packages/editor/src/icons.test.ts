import { expect, test } from "vitest";
import { assetLook, componentIcon, entityIcon } from "./icons.ts";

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

test("each Asset Kind has its icon, and its type stripe from the asset type colors", () => {
  expect(assetLook("icicle.scene")).toEqual({ icon: "scene", stripe: "scene" });
  expect(assetLook("icicle.gltf")).toEqual({ icon: "model", stripe: "mesh" });
  expect(assetLook("icicle.material")).toEqual({ icon: "material", stripe: "material" });
  expect(assetLook("icicle.texture")).toEqual({ icon: "texture", stripe: "texture" });
  expect(assetLook("icicle.vfx")).toEqual({ icon: "vfx", stripe: "vfx" });
  expect(assetLook("icicle.animationClip")).toEqual({ icon: "animation", stripe: "animation" });
  expect(assetLook("")).toEqual({ icon: "file", stripe: "other" });
});
