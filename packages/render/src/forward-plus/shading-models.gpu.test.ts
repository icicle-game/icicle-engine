import { expect, test } from "vitest";
import { readMaterial } from "../materials/material.ts";
import { forwardPlusScene, square } from "../test/forward-plus-scene.ts";
import { pbrShadingModel, toonShadingModel, unlitShadingModel } from "./shading-models.ts";

const models = [pbrShadingModel, unlitShadingModel, toonShadingModel];

/** The square with every vertex at UV (0.25, 0.5) in its first UV set and (0.75, 0.5) in its second. */
const twoUvSets = {
  ...square,
  attributes: new Uint32Array(
    Array.from({ length: 4 }, () => [
      ...new Uint32Array(new Float32Array([0.25, 0.5]).buffer),
      0xffffffff,
    ]).flat(),
  ),
  uv1: new Float32Array(Array.from({ length: 4 }, () => [0.75, 0.5]).flat()),
};

test.each(["icicle.pbr", "icicle.unlit", "icicle.toon"])(
  "%s samples its base color texture through the UV set baseColorTextureTexCoord names",
  async (model) => {
    const s = await forwardPlusScene(navigator.gpu, undefined, models, 8);
    // Red on the left half, green on the right.
    s.textures.place(
      "icicle.texture:halves.png",
      s.pages.add({
        colorSpace: "srgb",
        usage: "atlas",
        sampler: "nearest-clamp",
        sourceSize: [2, 1],
        pixelsPerUnit: 1,
        anchor: [0.5, 0.5],
        width: 2,
        height: 1,
        levels: [new Uint8Array([255, 0, 0, 255, 0, 255, 0, 255])],
      }),
    );
    const material = (texCoord: number) =>
      s.forwardPlus.materials.add(
        readMaterial(
          {
            shadingModel: `${model}@1`,
            params: {
              baseColorTexture: "icicle.texture:halves.png",
              baseColorTextureTexCoord: texCoord,
            },
          },
          models,
        ),
      );
    s.add(twoUvSets, material(0), -1.2);
    s.add(twoUvSets, material(1), 1.2);
    const pixels = await s.render();
    s.session.device.destroy();

    const hue = (x: number) => {
      const [r = 0, g = 0, b = 0] = s.pixel(pixels, x, 4);
      if (r > Math.max(g, b)) return "red";
      return g > Math.max(r, b) ? "green" : "neither";
    };
    expect([hue(1), hue(6)]).toEqual(["red", "green"]);
  },
);
