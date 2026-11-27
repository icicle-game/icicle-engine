import { describe, expect, test } from "vitest";
import {
  pbrShadingModel,
  toonShadingModel,
  unlitShadingModel,
} from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import { extractGiMaterial, GiMaterialTable } from "./gi-material-table.ts";

const models = [pbrShadingModel, toonShadingModel, unlitShadingModel];
const textures = {
  handleOf: (ref: string) =>
    ref === "icicle.texture:albedo.png" ? 7 : ref === "icicle.texture:emit.png" ? 11 : 0,
};

describe("GiMaterialTable", () => {
  test("extracts PBR, Toon and Unlit surface properties into compact GI records", () => {
    const pbr = readMaterial(
      {
        shadingModel: "icicle.pbr@2",
        params: {
          baseColorFactor: [0.8, 0.2, 0.1, 1],
          roughnessFactor: 0.4,
          emissiveFactor: [1.5, 0.5, 0],
          baseColorTexture: "icicle.texture:albedo.png",
          emissiveTexture: "icicle.texture:emit.png",
          uvScale: [2, 3],
          uvOffset: [0.25, -0.5],
        },
      },
      models,
    );
    const pbrRec = extractGiMaterial(pbr, textures);
    expect(pbrRec.baseColor).toEqual([0.8, 0.2, 0.1]);
    expect(pbrRec.roughness).toBeCloseTo(0.4, 5);
    expect(pbrRec.emissive).toEqual([1.5, 0.5, 0]);
    expect(pbrRec.baseColorTexture).toBe(7);
    expect(pbrRec.emissiveTexture).toBe(11);
    expect(pbrRec.uvScale).toEqual([2, 3]);
    expect(pbrRec.uvOffset).toEqual([0.25, -0.5]);

    const toon = readMaterial(
      {
        shadingModel: "icicle.toon@2",
        params: {
          baseColorFactor: [1, 0, 0, 1],
          shadeColorFactor: [0.2, 0, 0],
        },
      },
      models,
    );
    const toonRec = extractGiMaterial(toon, textures);
    expect(toonRec.baseColor[0]).toBeCloseTo(0.76, 3);
    expect(toonRec.roughness).toBeCloseTo(0.9, 5);

    const unlit = readMaterial(
      {
        shadingModel: "icicle.unlit@2",
        params: {
          baseColorFactor: [0.2, 0.9, 0.4, 1],
          baseColorTexture: "icicle.texture:albedo.png",
        },
      },
      models,
    );
    const unlitRec = extractGiMaterial(unlit, textures);
    expect(unlitRec.baseColor).toEqual([0, 0, 0]);
    expect(unlitRec.emissive).toEqual([0.2, 0.9, 0.4]);
    expect(unlitRec.emissiveTexture).toBe(7);
  });

  test("packs 48-byte slot records and clears removed slots", () => {
    const table = new GiMaterialTable(textures);
    const pbr = readMaterial(
      {
        shadingModel: "icicle.pbr@2",
        params: { baseColorFactor: [0.9, 0.1, 0.2, 1], roughnessFactor: 0.6 },
      },
      models,
    );
    table.set(2, pbr);
    const words = table.pack();
    expect(words.byteLength).toBe(3 * 48);
    const f32 = new Float32Array(words.buffer);
    expect(f32[2 * 12 + 0]).toBeCloseTo(0.9, 5);
    expect(f32[2 * 12 + 1]).toBeCloseTo(0.1, 5);
    expect(f32[2 * 12 + 2]).toBeCloseTo(0.2, 5);
    expect(f32[2 * 12 + 3]).toBeCloseTo(0.6, 5);

    table.remove(2);
    const cleared = new Float32Array(table.pack().buffer);
    expect(cleared[2 * 12 + 0]).toBe(0);
    expect(cleared[2 * 12 + 3]).toBe(1);
  });
});
