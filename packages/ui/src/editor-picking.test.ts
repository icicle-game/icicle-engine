import {
  ChildOf,
  createApp,
  definePlugin,
  type Entity,
  SceneId,
  Transform,
  TransformPlugin,
} from "@icicle-engine/core";
import {
  type CameraView,
  MeshExtract,
  MeshRenderer,
  RenderHidden,
  Visibility,
  VisibilityPlugin,
} from "@icicle-engine/render";
import { describe, expect, test } from "vitest";
import { pickSceneEntity, rayIntersectLocalAabb, unprojectViewportRay } from "./index.ts";

const PickTestComponents = definePlugin({
  name: "icicle.test_pick_components",
  register: [MeshRenderer, MeshExtract],
});

function makePerspectiveView(): CameraView {
  return {
    id: "cam-0",
    camera: 1 as Entity,
    window: "main",
    order: 0,
    clearColor: [0, 0, 0, 1],
    layers: 0xffffffff,
    path: { id: "icicle.forwardPlus", features: [] },
    target: {} as GPUTexture,
    viewport: [100, 50, 800, 600],
    // Camera at (0, 0, 6) looking down -Z.
    transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 6],
    // fovY = 90 deg, aspect = 4/3, reverse-Z perspective (p[11] = -1).
    projection: [0.75, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, -1, 0, 0, 0.1, 0],
  };
}

describe("Scene viewport 3D ray picking", () => {
  test("unprojectViewportRay produces exact world rays and respects uiScale and viewport bounds", () => {
    const view = makePerspectiveView();
    // Center of viewport [100, 50, 800, 600] is (500, 350).
    const center = unprojectViewportRay(view, 500, 350, 1);
    expect(center).toBeDefined();
    expect(center?.origin).toEqual([0, 0, 6]);
    expect(center?.direction[0]).toBeCloseTo(0, 5);
    expect(center?.direction[1]).toBeCloseTo(0, 5);
    expect(center?.direction[2]).toBeCloseTo(-1, 5);

    // At 1.25x UI scale, logical (400, 280) maps to physical (500, 350).
    const scaled = unprojectViewportRay(view, 400, 280, 1.25);
    expect(scaled?.direction[0]).toBeCloseTo(0, 5);
    expect(scaled?.direction[2]).toBeCloseTo(-1, 5);

    // Outside viewport returns undefined.
    expect(unprojectViewportRay(view, 50, 50, 1)).toBeUndefined();
  });

  test("rayIntersectLocalAabb finds nearest hit and rejects misses", () => {
    const tHit = rayIntersectLocalAabb([0, 0, 5], [0, 0, -1], [-1, -1, -1, 1, 1, 1]);
    expect(tHit).toBeCloseTo(4, 5);
    const tMiss = rayIntersectLocalAabb([2.5, 0, 5], [0, 0, -1], [-1, -1, -1, 1, 1, 1]);
    expect(tMiss).toBeNull();
  });

  test("pickSceneEntity selects nearest visible MeshRenderer, handles parented transforms, skips hidden entities, and returns null on empty sky", async () => {
    const app = createApp({ plugins: [TransformPlugin, VisibilityPlugin, PickTestComponents] });
    await app.start();
    try {
      const w = app.world;
      const view = makePerspectiveView();

      const nearCube = w.spawn(
        [SceneId, "near-cube"],
        [MeshRenderer, { mesh: "icicle.mesh:box" as never }],
        [Transform, { translation: [0, 0, 2] }],
      );
      const farCube = w.spawn(
        [SceneId, "far-cube"],
        [MeshRenderer, { mesh: "icicle.mesh:box" as never }],
        [Transform, { translation: [0, 0, -2] }],
      );
      const parentRig = w.spawn([Transform, { translation: [3, 0, 0] }]);
      const childCube = w.spawn(
        [SceneId, "child-cube"],
        [ChildOf, { parent: parentRig }],
        [MeshRenderer, { mesh: "icicle.mesh:box" as never }],
        [Transform, { translation: [0, 0, 0] }],
      );

      // Center click hits nearCube (closer than farCube along -Z).
      expect(pickSceneEntity(w, view, 500, 350, 1)).toBe(nearCube);

      // Hiding nearCube lets ray pass through and pick farCube!
      w.insert(nearCube, Visibility, { mode: "hidden" });
      expect(pickSceneEntity(w, view, 500, 350, 1)).toBe(farCube);

      // Click aimed at world (3, 0, 0): at z=0 (dist=6), ndcX = 0.75 * (3 / 6) = 0.375 -> px = 100 + (0.375*0.5 + 0.5)*800 = 650.
      expect(pickSceneEntity(w, view, 650, 350, 1)).toBe(childCube);

      // Empty sky click (top-left of viewport) returns null.
      expect(pickSceneEntity(w, view, 140, 80, 1)).toBeNull();

      // RenderHidden skips render-hidden entities even when Visibility is inherited.
      w.insertResource(RenderHidden, { entities: new Set([farCube]), only: false, version: 1 });
      expect(pickSceneEntity(w, view, 500, 350, 1)).toBeNull();
      w.insertResource(RenderHidden, { entities: new Set<Entity>(), only: false, version: 2 });
    } finally {
      await app.dispose();
    }
  });

  test("pickSceneEntity handles rotated & non-uniformly scaled OBBs, resident MeshExtract custom AABBs, and negative-near orthographic cameras", async () => {
    const app = createApp({ plugins: [TransformPlugin, VisibilityPlugin, PickTestComponents] });
    await app.start();
    try {
      const w = app.world;
      const view = makePerspectiveView();

      // Provide a mock MeshExtract resource with a custom wide AABB `[-2, -0.5, -0.5, 2, 0.5, 0.5]` for mesh id 42.
      w.insertResource(MeshExtract, {
        resolve: (mesh: number) =>
          mesh === 42 ? { mesh: { aabb: [-2, -0.5, -0.5, 2, 0.5, 0.5] } } : undefined,
      } as never);

      // Bar rotated 45 deg around Z (long axis along x=y diagonal!) and scaled [1, 0.5, 1] at z=0.
      const sin22_5 = Math.sin(Math.PI / 8);
      const cos22_5 = Math.cos(Math.PI / 8);
      const wideBar = w.spawn(
        [SceneId, "rotated-wide-bar"],
        [MeshRenderer, { mesh: 42 as never }],
        [
          Transform,
          {
            translation: [0, 0, 0],
            rotation: [0, 0, sin22_5, cos22_5],
            scale: [1, 0.5, 1],
          },
        ],
      );

      // Helper to map world point on z=0 to logical screen pixel for `view` (cam at z=6, p0=0.75, p5=1).
      const toScreen = (wx: number, wy: number): readonly [number, number] => {
        const ndcX = 0.75 * (wx / 6);
        const ndcY = 1.0 * (wy / 6);
        return [100 + (ndcX * 0.5 + 0.5) * 800, 50 + (0.5 - ndcY * 0.5) * 600];
      };

      // Point (1.1, 1.1, 0) lies along the +45° diagonal (within rotated half-length 2) -> HIT!
      const [hitX, hitY] = toScreen(1.1, 1.1);
      expect(pickSceneEntity(w, view, hitX, hitY, 1)).toBe(wideBar);

      // Point (1.1, -1.1, 0) lies perpendicular to the 45° rotated bar (outside half-height 0.25) -> MISS!
      const [missX, missY] = toScreen(1.1, -1.1);
      expect(pickSceneEntity(w, view, missX, missY, 1)).toBeNull();

      // Orthographic camera2d with negative near (-1000) and far (+1000): reverse-Z p10 = 1/2000, p14 = 1000/2000 = 0.5.
      const orthoView: CameraView = {
        ...view,
        transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
        projection: [0.1, 0, 0, 0, 0, 0.1, 0, 0, 0, 0, 1 / 2000, 0, 0, 0, 0.5, 1],
      };
      w.despawn(wideBar);
      const frontSprite = w.spawn(
        [SceneId, "ortho-front"],
        [MeshRenderer, { mesh: "icicle.mesh:box" as never }],
        [Transform, { translation: [0, 0, 2] }],
      );
      const midSprite = w.spawn(
        [SceneId, "ortho-mid"],
        [MeshRenderer, { mesh: "icicle.mesh:box" as never }],
        [Transform, { translation: [0, 0, 0] }],
      );
      const backSprite = w.spawn(
        [SceneId, "ortho-back"],
        [MeshRenderer, { mesh: "icicle.mesh:box" as never }],
        [Transform, { translation: [0, 0, -0.6] }],
      );
      // Ray starts at near plane (z = +1000), so frontSprite (z=+2) beats midSprite (z=0) beats backSprite (z=-0.6)!
      expect(pickSceneEntity(w, orthoView, 500, 350, 1)).toBe(frontSprite);
      w.insert(frontSprite, Visibility, { mode: "hidden" });
      expect(pickSceneEntity(w, orthoView, 500, 350, 1)).toBe(midSprite);
      w.insert(midSprite, Visibility, { mode: "hidden" });
      expect(pickSceneEntity(w, orthoView, 500, 350, 1)).toBe(backSprite);
    } finally {
      await app.dispose();
    }
  });
});
