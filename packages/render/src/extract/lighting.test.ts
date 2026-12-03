import { ChildOf, createApp, GlobalTransform, Transform } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import {
  DirectionalLight,
  extractLightingFromWorld,
  GPU_LIGHT_DIRECTIONAL,
  GPU_LIGHT_POINT,
  GPU_LIGHT_SPOT,
  LightingPlugin,
  PointLight,
  PostProcess,
  packLightBuffer,
  SkyEnvironment,
  SpotLight,
} from "./lighting.ts";
import { defaultLighting, ExtractedLighting, SceneLighting } from "./scene-lighting.ts";
import { RenderHidden, Visibility } from "./visibility.ts";

describe("LightingPlugin extraction and GPU light packing", () => {
  test("preserves SceneLighting verbatim when no lighting entities exist", async () => {
    const app = createApp({ plugins: [LightingPlugin] });
    await app.start();
    app.step(1 / 60);
    const extracted = app.world.resource(ExtractedLighting);
    expect(extracted?.lighting).toEqual(defaultLighting);
    expect(extracted?.lightCount).toBe(0);
    expect(extracted?.castShadows).toBe(true);
    expect(extracted?.sky).toBeUndefined();
    expect(extracted?.postProcess).toBeUndefined();
    await app.dispose();
  });

  test("extracts primary DirectionalLight, extra lights, PointLight, SpotLight, Sky, and PostProcess", async () => {
    const app = createApp({ plugins: [LightingPlugin] });
    await app.start();
    const { world } = app;
    world.insertResource(SceneLighting, defaultLighting);

    const sun = world.spawn();
    world.insert(sun, Transform, {
      translation: [0, 10, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(sun, DirectionalLight, {
      color: [1, 0.9, 0.8],
      intensity: 4,
      castShadows: false,
      shadowDistance: 80,
    });

    const fillDir = world.spawn();
    world.insert(fillDir, DirectionalLight, {
      color: [0.2, 0.3, 0.5],
      intensity: 1,
      castShadows: false,
      shadowDistance: 50,
    });

    const pt = world.spawn();
    world.insert(pt, Transform, {
      translation: [3, 2, -1],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(pt, PointLight, { color: [1, 0.2, 0.1], intensity: 12, range: 8 });

    const spot = world.spawn();
    world.insert(spot, Transform, {
      translation: [-2, 4, 5],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(spot, SpotLight, {
      color: [0.2, 1, 0.3],
      intensity: 20,
      range: 15,
      innerAngle: 0.3,
      outerAngle: 0.6,
    });

    const hiddenPt = world.spawn();
    world.insert(hiddenPt, PointLight, { color: [1, 1, 1], intensity: 50, range: 10 });
    world.insert(hiddenPt, Visibility, { mode: "hidden" });

    const skyEntity = world.spawn();
    world.insert(skyEntity, SkyEnvironment, {
      mode: "procedural",
      zenithColor: [0.1, 0.2, 0.8],
      horizonColor: [0.5, 0.6, 0.9],
      groundColor: [0.2, 0.15, 0.1],
      sunDiscSize: 0.03,
      sunDiscIntensity: 25,
      ambientIntensity: 0.5,
    });

    const postEntity = world.spawn();
    world.insert(postEntity, PostProcess, {
      tonemap: "aces",
      exposure: 1.5,
      bloomEnabled: true,
      bloomThreshold: 0.8,
      bloomIntensity: 0.4,
      bloomKnee: 0.5,
      fogMode: "exp2",
      fogColor: [0.4, 0.5, 0.6],
      fogStart: 10,
      fogEnd: 100,
      fogDensity: 0.02,
      vignetteIntensity: 0.3,
      vignetteSmoothness: 0.6,
    });

    app.step(1 / 60);
    const extracted = app.world.resource(ExtractedLighting);
    expect(extracted).toBeDefined();
    if (!extracted) return;

    // Primary directional light drives sunColor, castShadows, and shadowDistance.
    expect(extracted.lighting.sunColor[0]).toBeCloseTo(4, 4);
    expect(extracted.lighting.sunColor[1]).toBeCloseTo(3.6, 4);
    expect(extracted.castShadows).toBe(false);
    expect(extracted.shadowDistance).toBe(80);

    // Sky ambient overrides hemisphere sky/ground scaled by ambientIntensity.
    expect(extracted.lighting.sky[2]).toBeCloseTo((0.8 * 0.5 + 0.9 * 0.5) * 0.5, 4);
    expect(extracted.lighting.ground[0]).toBeCloseTo(0.1, 4);

    // 3 visible dynamic lights (fillDir + pt + spot; hiddenPt excluded).
    expect(extracted.lightCount).toBe(3);
    const header = new Uint32Array(extracted.lights, 0, 4);
    expect(header[0]).toBe(3);
    const f32 = new Float32Array(extracted.lights, 16);
    // Entry 0: extra directional
    expect(f32[7]).toBe(GPU_LIGHT_DIRECTIONAL);
    // Entry 1: point light at (3, 2, -1)
    expect(f32[16 + 0]).toBeCloseTo(3, 4);
    expect(f32[16 + 1]).toBeCloseTo(2, 4);
    expect(f32[16 + 2]).toBeCloseTo(-1, 4);
    expect(f32[16 + 3]).toBeCloseTo(8, 4);
    expect(f32[16 + 7]).toBe(GPU_LIGHT_POINT);
    // Entry 2: spot light at (-2, 4, 5)
    expect(f32[32 + 0]).toBeCloseTo(-2, 4);
    expect(f32[32 + 7]).toBe(GPU_LIGHT_SPOT);
    expect(f32[32 + 11]).toBeCloseTo(Math.cos(0.3), 4);
    expect(f32[32 + 12]).toBeCloseTo(Math.cos(0.6), 4);

    expect(extracted.sky?.mode).toBe("procedural");
    expect(extracted.postProcess?.tonemap).toBe("aces");
    expect(extracted.postProcess?.bloomEnabled).toBe(true);

    // Direct call produces deterministic output and reuses the packed buffer when unchanged.
    const again = extractLightingFromWorld(world, extracted);
    expect(again.lightCount).toBe(3);
    expect(again.lights).toBe(extracted.lights);
    expect(world.get(pt, GlobalTransform)).toBeDefined();

    // Parent Visibility: hidden hides child SkyEnvironment and PostProcess via InheritedVisibility.
    const parent = world.spawn();
    world.insert(parent, Visibility, { mode: "hidden" });
    world.insert(skyEntity, ChildOf, { parent });
    world.insert(postEntity, ChildOf, { parent });
    app.step(1 / 60);
    const hiddenByParent = app.world.resource(ExtractedLighting);
    expect(hiddenByParent?.sky).toBeUndefined();
    expect(hiddenByParent?.postProcess).toBeUndefined();

    // RenderHidden hides lights too (ADR-0037 drawn() seam).
    world.insertResource(RenderHidden, {
      entities: new Set([pt, spot, fillDir]),
      only: false,
      version: 1,
    });
    app.step(1 / 60);
    expect(app.world.resource(ExtractedLighting)?.lightCount).toBe(0);
    await app.dispose();
  });

  test("packLightBuffer packs header and 64-byte aligned entries", () => {
    const buf = packLightBuffer([
      {
        kind: GPU_LIGHT_POINT,
        position: [1, 2, 3],
        range: 12,
        direction: [0, -1, 0],
        color: [5, 10, 15],
        cosInner: 1,
        cosOuter: 1,
      },
    ]);
    expect(buf.byteLength).toBe(16 + 64);
    expect(new Uint32Array(buf, 0, 1)[0]).toBe(1);
    const f = new Float32Array(buf, 16);
    expect(Array.from(f.slice(0, 4))).toEqual([1, 2, 3, 12]);
    expect(Array.from(f.slice(8, 11))).toEqual([5, 10, 15]);
  });
});
