import { expect, test } from "vitest";
import { readMaterial } from "../materials/material.ts";
import { compileMaterialPasses } from "../test/compile-material-passes.ts";
import { forwardPlusScene, square } from "../test/forward-plus-scene.ts";
import type { BakedTexture } from "../textures/baked-texture.ts";
import { toonShadingModel } from "./shading-models.ts";

type Rgb = [number, number, number];

const normalize = (v: Rgb): Rgb => {
  const length = Math.hypot(...v);
  return v.map((c) => c / length) as Rgb;
};
const dot = (a: Rgb, b: Rgb) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const mix = (a: Rgb, b: Rgb, t: number): Rgb =>
  a.map((c, i) => c + ((b[i] as number) - c) * t) as Rgb;
const add = (...vs: Rgb[]): Rgb =>
  [0, 1, 2].map((i) => vs.reduce((s, v) => s + (v[i] as number), 0)) as Rgb;
const mul = (a: Rgb, b: Rgb): Rgb => a.map((c, i) => c * (b[i] as number)) as Rgb;
const saturate = (x: number) => Math.min(1, Math.max(0, x));
const linear = (byte: number) => {
  const c = byte / 255;
  return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
};

/** Khronos PBR Neutral, then sRGB-encoded bytes: what the forward+ tonemap writes. */
function displayed(color: Rgb): number[] {
  const x = Math.min(...color);
  let c = color.map((v) => v - (x < 0.08 ? x - 6.25 * x * x : 0.04)) as Rgb;
  const peak = Math.max(...c);
  const start = 0.76;
  if (peak >= start) {
    const d = 1 - start;
    const top = 1 - (d * d) / (peak + d - start);
    c = mix(
      c.map((v) => (v * top) / peak) as Rgb,
      [top, top, top],
      1 - 1 / (0.15 * (peak - top) + 1),
    );
  }
  const srgb = (v: number) => (v <= 0.0031308 ? 12.92 * v : 1.055 * v ** (1 / 2.4) - 0.055);
  return c.map((v) => Math.round(255 * srgb(saturate(v))));
}

const lighting = {
  sunColor: [0.6, 0.55, 0.5] as Rgb,
  sky: [0.5, 0.55, 0.6] as Rgb,
  ground: [0.05, 0.04, 0.02] as Rgb,
};

const params = {
  baseColorFactor: [0.8, 0.5, 0.3, 1],
  shadeColorFactor: [0.6, 0.3, 0.6],
  shadeMultiplyTexture: "icicle.texture:shade.png",
  shadingShiftFactor: -0.1,
  shadingToonyFactor: 0.6,
  giEqualizationFactor: 0.5,
  emissiveFactor: [0.02, 0, 0.05],
};
/** The sRGB texel of shade.png. */
const shadeTexel = [128, 255, 200];

/**
 * The MToon 1.0 reference formulas for `params` under `lighting` with the sun toward `sun`, at
 * normal `n` and sun visibility `shadow`.
 */
function mtoon(n: Rgb, sun: Rgb, shadow: number): Rgb {
  const base = params.baseColorFactor.slice(0, 3) as Rgb;
  const shade = mul(params.shadeColorFactor as Rgb, shadeTexel.map(linear) as Rgb);
  const toony = params.shadingToonyFactor;
  const l = normalize(sun);
  const shading =
    saturate((dot(n, l) + params.shadingShiftFactor - (-1 + toony)) / (2 - 2 * toony)) * shadow;
  const direct = mul(mix(shade, base, shading), lighting.sunColor);
  const rawGi = (d: Rgb) => mix(lighting.ground, lighting.sky, saturate(d[1] * 0.5 + 0.5));
  const uniformedGi = mix(rawGi([0, 1, 0]), rawGi([0, -1, 0]), 0.5);
  const gi = mix(rawGi(n), uniformedGi, params.giEqualizationFactor);
  return add(direct, mul(gi, base), params.emissiveFactor as Rgb);
}

const size = 16;

/** A forward+ scene under `lighting` holding the toon Material and shade.png. */
async function toonScene(sunDirection: Rgb) {
  const s = await forwardPlusScene(navigator.gpu, undefined, [toonShadingModel], size);
  s.frame.lighting = { ...lighting, sunDirection };
  const shadeTexture: BakedTexture = {
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [1, 1],
    pixelsPerUnit: 1,
    anchor: [0.5, 0.5],
    width: 1,
    height: 1,
    levels: [new Uint8Array([...shadeTexel, 255])],
  };
  s.textures.place(params.shadeMultiplyTexture, s.pages.add(shadeTexture));
  const material = s.forwardPlus.materials.add(
    readMaterial({ shadingModel: "icicle.toon@1", params }, [toonShadingModel]),
  );
  return { ...s, material };
}

const expectClose = (actual: number[], expected: number[]) => {
  actual.slice(0, 3).forEach((v, i) => {
    expect(Math.abs(v - (expected[i] as number)), `channel ${i}`).toBeLessThanOrEqual(2);
  });
};

test("a toon surface under one sun and hemisphere GI matches the MToon formulas within 2/255", async () => {
  // Low enough that the surface falls inside the shading band, between shade and base color.
  const sun: Rgb = [1, 0, 0.2];
  const s = await toonScene(sun);
  // Tilted 30° up, so GI equalization changes the result.
  const n: Rgb = [0, 0.5, Math.sqrt(3) / 2];
  s.add(square, s.material, [1, 0, 0, 0, 0, n[2], n[1], 0, 0, -n[1], n[2], 0]);

  const pixels = await s.render();
  s.session.device.destroy();

  expectClose(s.pixel(pixels, size / 2, size / 2), displayed(mtoon(n, sun, 1)));
});

test("where a shadow falls, a toon surface shows its shade color instead of going black", async () => {
  const sun: Rgb = [1, 0, 1];
  const s = await toonScene(sun);
  s.add(square, s.material);
  // A half-size square 1 m toward the sun casts a 1 m shadow on the middle of the first.
  s.add(square, s.material, [0.5, 0, 0, 1, 0, 0.5, 0, 0, 0, 0, 0.5, 1]);

  const pixels = await s.render();
  s.session.device.destroy();

  const n: Rgb = [0, 0, 1];
  const shadowed = s.pixel(pixels, size / 2, size / 2);
  expectClose(s.pixel(pixels, 2, size / 2), displayed(mtoon(n, sun, 1)));
  expectClose(shadowed, displayed(mtoon(n, sun, 0)));
  expect(Math.min(...shadowed.slice(0, 3))).toBeGreaterThan(40);
});

test("icicle.toon compiles in every Material Pass and Render State at every Capability Tier, one Draw Bucket each, outline included though its default width keeps it out", async () => {
  const results = await compileMaterialPasses(navigator.gpu, [toonShadingModel]);

  expect(results.filter((r) => r.status !== "ready")).toEqual([]);
  const t0 = results.filter((r) => r.tier === "T0").map((r) => r.drawBucket);
  expect(t0.filter((key) => key.includes("icicle.toon")).sort()).toEqual([
    "icicle.opaque/icicle.toon/mask",
    "icicle.opaque/icicle.toon/mask,doubleSided",
    "icicle.opaque/icicle.toon/opaque",
    "icicle.opaque/icicle.toon/opaque,doubleSided",
    "icicle.outline/icicle.toon/mask",
    "icicle.outline/icicle.toon/mask,doubleSided",
    "icicle.outline/icicle.toon/opaque",
    "icicle.outline/icicle.toon/opaque,doubleSided",
    "icicle.prepass/icicle.toon/mask",
    "icicle.prepass/icicle.toon/mask,doubleSided",
    "icicle.shadow/icicle.toon/mask",
    "icicle.shadow/icicle.toon/mask,doubleSided",
  ]);
}, 20_000);
