import {
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
  tomlText,
  Volume,
} from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { camera3d } from "../extract/camera.ts";
import { DirectionalLight } from "../extract/lighting.ts";
import {
  LightmapGI,
  LightmapImportanceVolume,
  LightmapStatic,
} from "../extract/lightmap-plugin.ts";
import { MeshRenderer } from "../extract/mesh-renderer.ts";
import { RenderPlugins } from "../extract/render-plugins.ts";
import { encodeBakedMesh } from "../pools/baked-mesh.ts";
import { createBoxMesh, createPlaneMesh } from "../primitives.ts";

function buildAssets() {
  const floor = createPlaneMesh(6, 6);
  const wall = createBoxMesh(0.2, 2.5, 3);
  const blocker = createPlaneMesh(2.2, 2.2);
  const dynamicBox = createBoxMesh(0.4, 0.4, 0.4);
  return definePlugin({
    name: "test.lightmap_gpu_assets",
    register: [
      memoryAssetSource("test.lightmapGpuFiles", {
        "floor.mesh": encodeBakedMesh({
          ...floor,
          sections: [
            {
              material: "icicle.material:neutral.material",
              firstCluster: 0,
              clusterCount: floor.sections[0]?.clusterCount ?? 1,
            },
          ],
        }),
        "wall.mesh": encodeBakedMesh({
          ...wall,
          sections: [
            {
              material: "icicle.material:red.material",
              firstCluster: 0,
              clusterCount: wall.sections[0]?.clusterCount ?? 1,
            },
          ],
        }),
        "blocker.mesh": encodeBakedMesh({
          ...blocker,
          sections: [
            {
              material: "icicle.material:neutral.material",
              firstCluster: 0,
              clusterCount: blocker.sections[0]?.clusterCount ?? 1,
            },
          ],
        }),
        "dyn.mesh": encodeBakedMesh({
          ...dynamicBox,
          sections: [
            {
              material: "icicle.material:neutral.material",
              firstCluster: 0,
              clusterCount: dynamicBox.sections[0]?.clusterCount ?? 1,
            },
          ],
        }),
        "neutral.material": tomlText({
          shadingModel: "icicle.pbr@1",
          params: {
            baseColorFactor: [0.85, 0.85, 0.85, 1],
            roughnessFactor: 0.9,
            metallicFactor: 0,
          },
        }),
        "red.material": tomlText({
          shadingModel: "icicle.pbr@1",
          params: {
            baseColorFactor: [0.95, 0.05, 0.05, 1],
            emissiveFactor: [4.0, 0.0, 0.0],
            roughnessFactor: 0.9,
            metallicFactor: 0,
          },
        }),
      }),
    ],
  });
}

describe("Lightmap GI GPU rendering", () => {
  for (const pathId of ["icicle.forwardPlus", "icicle.visibilityBuffer"] as const) {
    test(`renders baked RGBM lightmap, shadow contrast, probe fallback and view modes on ${pathId} within default WebGPU limits`, async () => {
      const images = new Map<string, Uint8Array>();
      const host: Host = {
        sharedMemory: false,
        threads: false,
        canBlock: false,
        coreBudget: 1,
        gpu: navigator.gpu,
        async writeImage(path, image) {
          images.set(path, new Uint8Array(image.data));
        },
      };
      const app = createApp({
        plugins: [InspectionPlugin, RenderPlugins, buildAssets()],
        host,
        configure: { "icicle.render": { width: 96, height: 64 } },
      });
      await app.start();
      const client = createInspectionClient(serveInspection(app));

      const floorMesh = app.assets.load("icicle.mesh:floor.mesh");
      const wallMesh = app.assets.load("icicle.mesh:wall.mesh");
      const blockerMesh = app.assets.load("icicle.mesh:blocker.mesh");
      const dynMesh = app.assets.load("icicle.mesh:dyn.mesh");
      await app.assets.settled();

      // Overhead camera looking straight down onto the floor (rotation -90° around X).
      const half = -Math.PI / 4;
      app.world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.04, 1], path: pathId }), [
        Transform,
        { translation: [0, 7.5, 0], rotation: [Math.sin(half), 0, 0, Math.cos(half)] },
      ]);
      app.world.spawn(
        [Transform],
        [MeshRenderer, { mesh: floorMesh }],
        [LightmapStatic, { scale: 1 }],
      );
      // Emissive red wall on -X edge.
      app.world.spawn(
        [Transform, { translation: [-2.6, 1.25, 0] }],
        [MeshRenderer, { mesh: wallMesh }],
        [LightmapStatic, { scale: 0.5 }],
      );
      // Floating shadow caster on +X side (elevated out of direct floor contact, hidden after bake so floor shadow is visible).
      const blocker = app.world.spawn(
        [Transform, { translation: [1.6, 1.8, 0] }],
        [MeshRenderer, { mesh: blockerMesh }],
        [LightmapStatic, { castShadow: true, receiveLightmap: false }],
      );
      // Dynamic unbaked cube receiving volumetric probe irradiance.
      app.world.spawn(
        [Transform, { translation: [-1.8, 0.4, 1.8] }],
        [MeshRenderer, { mesh: dynMesh }],
      );
      // Overhead directional sun (+Z column points toward sun = +Y when rotated -90° around X -> use +90° around X so +Z -> +Y? Wait: Ry/Rx: Rx(-pi/2) maps (0,0,1)->(0,1,0)!).
      app.world.spawn(
        [Transform, { rotation: [Math.sin(half), 0, 0, Math.cos(half)] }],
        [DirectionalLight, { color: [1, 1, 1], intensity: 4, castShadows: true }],
      );
      app.world.spawn(
        [Transform, { translation: [0, 1.5, 0] }],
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
      expect(baked.bakedEntities).toBe(2);
      expect(baked.atlasCount).toBe(1);
      expect(baked.probeCount).toBeGreaterThan(0);

      // Remove blocker so overhead camera directly sees the baked shadow footprint on the floor.
      app.world.despawn(blocker);
      app.step(1 / 60);
      await client.call("render.ready", {});
      app.step(1 / 60);

      // 1. Lit mode must compile all pipelines cleanly with baked irradiance visible.
      const litShot = await client.call("render.screenshot", { path: `${pathId}-lit.png` });
      expect(litShot.failedPipelines).toBeUndefined();
      expect(litShot.likelyBlank).toBe(false);

      // 2. Lightmap view mode shows red color bleed near -X wall and darker baked shadow on +X floor.
      await client.call("render.set_view_mode", { mode: "lightmap" });
      app.step(1 / 60);
      await client.call("render.ready", {});
      const lmShot = await client.call("render.screenshot", { path: `${pathId}-lm.png` });
      expect(lmShot.failedPipelines).toBeUndefined();
      expect(lmShot.likelyBlank).toBe(false);
      const lm = images.get(`${pathId}-lm.png`);
      expect(lm).toBeDefined();
      if (lm) {
        const px = (x: number, y: number) => {
          const o = (y * 96 + x) * 4;
          return [lm[o] ?? 0, lm[o + 1] ?? 0, lm[o + 2] ?? 0] as const;
        };
        // Floor spans horizontally across the middle of the 96x64 frame:
        // Left near red wall (x=28, y=32): R clearly dominates B.
        const nearWall = px(28, 32);
        expect(nearWall[0]).toBeGreaterThan(nearWall[2] + 25);
        // Sunlit floor center (x=48, y=18) brighter than baked shadow region (x=66, y=32).
        const sunlit = px(48, 18);
        const shadow = px(66, 32);
        expect(sunlit[1]).toBeGreaterThan(shadow[1] + 25);
      }

      // 3. Lightmap density view mode renders cleanly with zero shader errors.
      await client.call("render.set_view_mode", { mode: "lightmapDensity" });
      app.step(1 / 60);
      await client.call("render.ready", {});
      const densShot = await client.call("render.screenshot", { path: `${pathId}-dens.png` });
      expect(densShot.failedPipelines).toBeUndefined();
      expect(densShot.likelyBlank).toBe(false);

      // 4. Clearing removes baked lightmaps cleanly without crashing.
      await client.call("lightmap.clear", {});
      app.step(1 / 60);
      const clearedShot = await client.call("render.screenshot", { path: `${pathId}-cleared.png` });
      expect(clearedShot.failedPipelines).toBeUndefined();

      await app.dispose();
    }, 30_000);
  }
});
