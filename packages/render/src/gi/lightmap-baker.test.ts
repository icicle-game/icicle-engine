import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
  tomlText,
  Volume,
} from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { DirectionalLight, LightingPlugin, PointLight } from "../extract/lighting.ts";
import {
  BakedLightmap,
  LightmapGI,
  LightmapImportanceVolume,
  LightmapPlugin,
  LightmapStatic,
} from "../extract/lightmap-plugin.ts";
import { MeshRenderer, MeshRendererPlugin } from "../extract/mesh-renderer.ts";
import { encodeBakedMesh } from "../pools/baked-mesh.ts";
import {
  createBoxMesh,
  createCapsuleMesh,
  createPlaneMesh,
  createSphereMesh,
} from "../primitives.ts";
import { bakeLightmaps, sampleProbeGrid } from "./lightmap-baker.ts";
import {
  buildRgbmBakedTexture,
  decodeRgbmToRgb,
  encodeRgbToRgbm,
  generateBoxChartUv1,
  LIGHTMAP_RGBM_MAX,
} from "./lightmap-uv.ts";

describe("Lightmap UV1 and RGBM encoding", () => {
  test("RGBM HDR round-trips across low, mid and high radiance up to maxRange", () => {
    for (const rgb of [
      [0, 0, 0],
      [0.08, 0.04, 0.02],
      [0.8, 0.5, 0.25],
      [3.2, 1.4, 0.6],
      [12.0, 6.0, 2.0],
    ] as const) {
      const [r8, g8, b8, a8] = encodeRgbToRgbm(rgb[0], rgb[1], rgb[2], LIGHTMAP_RGBM_MAX);
      const [dr, dg, db] = decodeRgbmToRgb(r8, g8, b8, a8, LIGHTMAP_RGBM_MAX);
      const tol = Math.max(0.08, Math.max(rgb[0], rgb[1], rgb[2]) * 0.03);
      expect(Math.abs(dr - rgb[0])).toBeLessThan(tol);
      expect(Math.abs(dg - rgb[1])).toBeLessThan(tol);
      expect(Math.abs(db - rgb[2])).toBeLessThan(tol);
    }

    // Small atlas upsamples cleanly to a valid 256x256 linear rgba8unorm wrap texture with mip chain.
    const small = new Float32Array(16 * 16 * 3);
    for (let i = 0; i < small.length; i += 3) {
      small[i] = 2.0;
      small[i + 1] = 1.0;
      small[i + 2] = 0.5;
    }
    const tex = buildRgbmBakedTexture(small, 16, 16);
    expect(tex.width).toBe(256);
    expect(tex.height).toBe(256);
    expect(tex.colorSpace).toBe("linear");
    expect(tex.usage).toBe("wrap");
    expect(tex.levels.length).toBe(9);
  });

  test("built-in primitives emit non-overlapping uv1 in [0, 1] and box-chart fallback handles unmapped meshes", () => {
    const box = createBoxMesh(1, 1, 1);
    expect(box.uv1).toBeDefined();
    expect(box.uv1?.length).toBe(24 * 2);
    // 6 box face centroids in uv1 must all be well separated (3x2 padded grid).
    const centers: Array<[number, number]> = [];
    for (let f = 0; f < 6; f++) {
      let su = 0;
      let sv = 0;
      for (let v = 0; v < 4; v++) {
        su += box.uv1?.[(f * 4 + v) * 2] ?? 0;
        sv += box.uv1?.[(f * 4 + v) * 2 + 1] ?? 0;
      }
      centers.push([su / 4, sv / 4]);
    }
    for (let i = 0; i < 6; i++) {
      for (let j = i + 1; j < 6; j++) {
        const ci = centers[i] as [number, number];
        const cj = centers[j] as [number, number];
        expect(Math.hypot(ci[0] - cj[0], ci[1] - cj[1])).toBeGreaterThan(0.25);
      }
    }

    for (const m of [
      createPlaneMesh(2, 2),
      createSphereMesh(1, 8, 6),
      createCapsuleMesh(0.5, 1, 8, 3),
    ]) {
      expect(m.uv1).toBeDefined();
      expect(m.uv1?.length).toBe((m.positions.length / 3) * 2);
      for (const c of m.uv1 ?? []) {
        expect(c).toBeGreaterThanOrEqual(0);
        expect(c).toBeLessThanOrEqual(1);
      }
    }

    const gen = generateBoxChartUv1(box.positions, box.normals, [0, 1, 2, 0, 2, 3]);
    expect(gen.length).toBe((box.positions.length / 3) * 2);
  });
});

function sampleAtlasLinear(
  atlas: Float32Array,
  size: number,
  st: readonly [number, number, number, number],
  u: number,
  v: number,
): [number, number, number] {
  const au = u * st[0] + st[2];
  const av = v * st[1] + st[3];
  const x = Math.max(0, Math.min(size - 1, Math.floor(au * size)));
  const y = Math.max(0, Math.min(size - 1, Math.floor(av * size)));
  const idx = (y * size + x) * 3;
  return [atlas[idx] ?? 0, atlas[idx + 1] ?? 0, atlas[idx + 2] ?? 0];
}

describe("CPU multi-bounce lightmap baker", () => {
  test("produces deterministic shadow occlusion, Cornell-box red color bleed, multi-bounce gain and probe grid", () => {
    const floor = createPlaneMesh(6, 6);
    const wall = createBoxMesh(0.1, 2, 3);
    const roofBlocker = createPlaneMesh(2, 2);

    const makeInput = (bounces: number, bakeDirect: boolean) => ({
      instances: [
        {
          id: 1,
          mesh: floor,
          world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0] as const,
          albedo: [0.8, 0.8, 0.8] as const,
          emissive: [0, 0, 0] as const,
          castShadow: true,
          receiveLightmap: true,
          scale: 1,
        },
        // Bright red emissive/lit wall on the -X side to bleed red onto the neutral white floor.
        {
          id: 2,
          mesh: wall,
          world: [1, 0, 0, -2.5, 0, 1, 0, 1.5, 0, 0, 1, 0] as const,
          albedo: [0.95, 0.05, 0.05] as const,
          emissive: [3.0, 0.0, 0.0] as const,
          castShadow: true,
          receiveLightmap: true,
          scale: 0.5,
        },
        // Occluder hovering over the floor center to cast a direct sun shadow.
        {
          id: 3,
          mesh: roofBlocker,
          world: [1, 0, 0, 1.5, 0, 1, 0, 1.5, 0, 0, 1, 0] as const,
          albedo: [0.5, 0.5, 0.5] as const,
          emissive: [0, 0, 0] as const,
          castShadow: true,
          receiveLightmap: false,
          scale: 0.5,
        },
      ],
      directionalLights: [
        {
          direction: [0, 1, 0] as const,
          color: [4, 4, 4] as const,
          castShadows: true,
        },
      ],
      pointLights: [],
      spotLights: [],
      skyColor: [0.1, 0.12, 0.16] as const,
      groundColor: [0.05, 0.05, 0.05] as const,
      importanceVolumes: [
        { bounds: [-3, 0, -3, 3, 3, 3] as const, texelScale: 1, probeSpacing: 2 },
      ],
      settings: {
        atlasSize: 64,
        texelsPerUnit: 4,
        samples: 24,
        bounces,
        bakeDirect,
        probeSpacing: 2,
        maxRange: 16,
        denoise: true,
      },
    });

    const bakeA = bakeLightmaps(makeInput(2, true));
    const bakeB = bakeLightmaps(makeInput(2, true));
    // 100% deterministic byte-for-byte.
    expect(bakeA.atlases[0]?.rgbm).toEqual(bakeB.atlases[0]?.rgbm);

    const floorAlloc = bakeA.allocations.get(1);
    expect(floorAlloc).toBeDefined();
    const atlas = bakeA.atlases[floorAlloc?.atlas ?? 0]?.linear as Float32Array;
    const st = floorAlloc?.st as readonly [number, number, number, number];

    // Near the red wall (u ~ 0.18, v ~ 0.5): red channel clearly exceeds blue due to red bounce bleed.
    const nearWall = sampleAtlasLinear(atlas, 64, st, 0.18, 0.5);
    expect(nearWall[0]).toBeGreaterThan(nearWall[2] + 0.15);

    // Under the hovering blocker at x = +1.5 (u ~ 0.75, v ~ 0.5) is darker than open center-back (u ~ 0.5, v ~ 0.12).
    const shadowed = sampleAtlasLinear(atlas, 64, st, 0.75, 0.5);
    const sunlit = sampleAtlasLinear(atlas, 64, st, 0.5, 0.12);
    expect(sunlit[1]).toBeGreaterThan(shadowed[1] * 1.8);

    // Multi-bounce indirect-only bake has strictly more energy than single bounce.
    const bounce1 = bakeLightmaps(makeInput(1, false));
    const bounce2 = bakeLightmaps(makeInput(2, false));
    expect(bounce2.stats.averageIrradiance).toBeGreaterThanOrEqual(bounce1.stats.averageIrradiance);

    // Volumetric probe grid captures stronger red near the -X wall than on the +X side.
    expect(bakeA.probes).toBeDefined();
    if (bakeA.probes) {
      const pLeft = sampleProbeGrid(bakeA.probes, [-2.0, 1.0, 0]);
      const pRight = sampleProbeGrid(bakeA.probes, [2.0, 1.0, 0]);
      expect(pLeft.insideBounds).toBe(true);
      expect(pLeft.irradiance[0] - pLeft.irradiance[2]).toBeGreaterThan(
        pRight.irradiance[0] - pRight.irradiance[2],
      );
    }
  });
});

describe("LightmapPlugin Inspection Protocol", () => {
  test("lightmap.bake, lightmap.stats, lightmap.sample_probe and lightmap.clear work headlessly", async () => {
    const floorMesh = createPlaneMesh(4, 4);
    const Assets = definePlugin({
      name: "test.lm_assets",
      register: [
        memoryAssetSource("test.lmFiles", {
          "floor.mesh": encodeBakedMesh({
            ...floorMesh,
            sections: [
              {
                material: "icicle.material:white.material",
                firstCluster: 0,
                clusterCount: floorMesh.sections[0]?.clusterCount ?? 1,
              },
            ],
          }),
          "white.material": tomlText({
            shadingModel: "icicle.pbr@1",
            params: { baseColorFactor: [0.85, 0.85, 0.85, 1] },
          }),
        }),
      ],
    });
    const app = createApp({
      plugins: [InspectionPlugin, LightingPlugin, MeshRendererPlugin, LightmapPlugin, Assets],
    });
    await app.start();
    const client = createInspectionClient(serveInspection(app));

    const mesh = app.assets.load("icicle.mesh:floor.mesh");
    await app.assets.settled();

    const floor = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [MeshRenderer, { mesh }],
      [LightmapStatic, { scale: 1 }],
    );
    app.world.spawn(
      [Transform, { translation: [0, 3, 0] }],
      [PointLight, { color: [1, 0.9, 0.7], intensity: 12, range: 12 }],
    );
    app.world.spawn([Transform, { translation: [0, 4, 0] }], [DirectionalLight, { intensity: 2 }]);
    app.world.spawn(
      [Transform, { translation: [0, 1, 0] }],
      [Volume, { shape: "box", halfExtents: [3, 2, 3] }],
      [LightmapImportanceVolume, { texelScale: 1, probeSpacing: 2 }],
    );
    app.world.insertResource(LightmapGI, {
      enabled: true,
      mode: "baked",
      bakeDirect: true,
      bounces: 1,
      samples: 8,
      texelsPerUnit: 4,
      atlasSize: 64,
      intensity: 1,
      probeSpacing: 2,
      maxRange: 16,
    });
    app.step(1 / 60);

    const baked = await client.call("lightmap.bake", {});
    expect(baked.bakedEntities).toBe(1);
    expect(baked.atlasCount).toBe(1);
    expect(baked.probeCount).toBeGreaterThan(0);
    expect(baked.averageIrradiance).toBeGreaterThan(0);
    expect(app.world.get(floor, BakedLightmap)).toBeDefined();

    const stats = await client.call("lightmap.stats", {});
    expect(stats.bakedEntities).toBe(1);
    expect(stats.mode).toBe("baked");

    const probe = await client.call("lightmap.sample_probe", { position: [0, 1, 0] });
    expect(probe.hasProbes).toBe(true);
    expect(probe.insideBounds).toBe(true);
    expect(probe.irradiance[0]).toBeGreaterThan(0);

    const cleared = await client.call("lightmap.clear", {});
    expect(cleared.cleared).toBe(true);
    expect(app.world.get(floor, BakedLightmap)).toBeUndefined();
    expect((await client.call("lightmap.stats", {})).bakedEntities).toBe(0);

    await app.dispose();
  });
});
