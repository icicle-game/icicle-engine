import { expect, test } from "vitest";
import { dropRecipe, uniqueSceneId } from "./drop-recipes.ts";

test("a Drop Recipe spawns a Scene Instance, a Mesh Renderer or a Particle System at the point, and nothing for other kinds", () => {
  expect(dropRecipe("icicle.mesh", "m.glb#mesh/A", [1, 2, 3])).toEqual({
    "icicle.Transform": { translation: [1, 2, 3] },
    "icicle.MeshRenderer": { mesh: "icicle.mesh:m.glb#mesh/A" },
  });
  expect(dropRecipe("icicle.vfx", "fx/spark.ivfx", [0, 0, 0])).toMatchObject({
    "icicle.ParticleSystem": { effect: "icicle.vfx:fx/spark.ivfx" },
  });
  expect(dropRecipe("icicle.texture", "ui/moss.png", [0, 0, 0])).toBeUndefined();
  expect(dropRecipe("icicle.material", "m.imat", [0, 0, 0])).toBeUndefined();
});

test("a placed Asset is named after its file, with -2, -3 while the name is taken", async () => {
  const taken = new Set(["rock", "rock-2"]);
  expect(await uniqueSceneId("models/rock.glb#scene", async (id) => taken.has(id))).toBe("rock-3");
  expect(await uniqueSceneId("levels/crate.iscene", async (id) => taken.has(id))).toBe("crate");
});
