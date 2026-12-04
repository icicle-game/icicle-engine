import { createApp, Transform, Volume, VolumeFlag } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { camera3d } from "./camera.ts";
import {
  extractLightingFromWorld,
  LightingPlugin,
  PostProcess,
  SkyEnvironment,
} from "./lighting.ts";
import { ExtractedLighting } from "./scene-lighting.ts";
import { Visibility } from "./visibility.ts";

describe("PostProcess and SkyEnvironment Volume blending", () => {
  test("blends PostProcess smoothly over global base using blendRadius, priority and camera position", async () => {
    const app = createApp({ plugins: [LightingPlugin] });
    await app.start();

    const cam = app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 20] }]);
    // Global non-Volume base.
    app.world.spawn([
      PostProcess,
      {
        tonemap: "pbrNeutral",
        exposure: 0,
        bloomEnabled: false,
        bloomIntensity: 0.2,
        fogMode: "none",
        fogColor: [0, 0, 0],
        vignetteIntensity: 0,
      },
    ]);
    // Low-priority warm zone covering x in [-2, 2] with blendRadius = 2.
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { shape: "box", halfExtents: [2, 2, 2], blendRadius: 2, priority: 1 }],
      [
        PostProcess,
        {
          tonemap: "aces",
          exposure: 2,
          bloomEnabled: true,
          bloomIntensity: 1.0,
          fogMode: "exp2",
          fogColor: [1, 0.5, 0],
          vignetteIntensity: 0.6,
        },
      ],
    );
    // Higher-priority cave zone inside x in [-1, 1], weight = 0.5.
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { shape: "box", halfExtents: [1, 1, 1], priority: 5, weight: 0.5 }],
      [PostProcess, { exposure: -2, vignetteIntensity: 1.0 }],
    );

    // Outside all volumes -> exact global base.
    app.step(1 / 60);
    const far = app.world.resource(ExtractedLighting)?.postProcess;
    expect(far?.exposure).toBeCloseTo(0, 5);
    expect(far?.tonemap).toBe("pbrNeutral");
    expect(far?.bloomEnabled).toBe(false);

    // Halfway through blendRadius (distance = 1 out of 2 -> smoothstep = 0.5).
    app.world.insert(cam, Transform, { translation: [0, 0, 3] });
    app.step(1 / 60);
    const mid = app.world.resource(ExtractedLighting)?.postProcess;
    expect(mid?.exposure).toBeCloseTo(1.0, 5);
    expect(mid?.bloomIntensity).toBeCloseTo(0.6, 5);
    expect(mid?.fogColor[0]).toBeCloseTo(0.5, 5);
    expect(mid?.vignetteIntensity).toBeCloseTo(0.3, 5);
    expect(mid?.tonemap).toBe("aces");
    expect(mid?.bloomEnabled).toBe(true);

    // Inside both volumes: warm (exposure 2) then cave (weight 0.5 toward -2 -> 0).
    app.world.insert(cam, Transform, { translation: [0, 0, 0] });
    app.step(1 / 60);
    const inner = app.world.resource(ExtractedLighting)?.postProcess;
    expect(inner?.exposure).toBeCloseTo(0, 5);
    expect(inner?.vignetteIntensity).toBeCloseTo(0.8, 5);

    await app.dispose();
  });

  test("blends SkyEnvironment Volumes, respects unbound, disabled flags and hidden visibility", async () => {
    const app = createApp({ plugins: [LightingPlugin] });
    await app.start();

    app.world.spawn(...camera3d(), [Transform, { translation: [50, 0, 0] }]);
    app.world.spawn([
      SkyEnvironment,
      {
        zenithColor: [0, 0, 1],
        horizonColor: [0, 0, 1],
        groundColor: [0, 0, 0],
        ambientIntensity: 1,
      },
    ]);
    const unboundSky = app.world.spawn(
      [Transform],
      [Volume, { flags: VolumeFlag.Enabled | VolumeFlag.Unbound, priority: 1, weight: 0.5 }],
      [
        SkyEnvironment,
        {
          zenithColor: [1, 0, 0],
          horizonColor: [1, 0, 0],
          groundColor: [1, 1, 1],
          ambientIntensity: 3,
        },
      ],
    );
    // Disabled volume ignored.
    app.world.spawn(
      [Transform],
      [Volume, { flags: VolumeFlag.Unbound, priority: 99 }],
      [SkyEnvironment, { ambientIntensity: 9 }],
    );

    const blended = extractLightingFromWorld(app.world);
    expect(blended.sky?.zenithColor[0]).toBeCloseTo(0.5, 5);
    expect(blended.sky?.zenithColor[2]).toBeCloseTo(0.5, 5);
    expect(blended.sky?.ambientIntensity).toBeCloseTo(2.0, 5);

    // Hidden SkyEnvironment Volume is skipped.
    app.world.insert(unboundSky, Visibility, { mode: "hidden" });
    app.step(1 / 60);
    const afterHide = app.world.resource(ExtractedLighting);
    expect(afterHide?.sky?.zenithColor[0]).toBeCloseTo(0, 5);
    expect(afterHide?.sky?.ambientIntensity).toBeCloseTo(1, 5);

    await app.dispose();
  });
});
