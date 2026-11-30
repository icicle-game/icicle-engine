import { describe, expect, test } from "vitest";
import { raycastUiQuad } from "./raycast-ui.ts";

describe("3D world-space UI quad raycasting", () => {
  test("computes exact UV and panel pixel coordinates for translated and rotated UI quad", () => {
    // Panel at z = 0 facing +Z, width = 2m, height = 1m, texture 400x200.
    const identity: readonly number[] = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
    // Ray from (0.5, 0.25, 3) pointing straight along -Z hits local (0.5, 0.25):
    // u = 0.5 / 2 + 0.5 = 0.75 -> px = 300; v = 0.5 - 0.25 / 1 = 0.25 -> py = 50.
    const hit = raycastUiQuad([0.5, 0.25, 3], [0, 0, -1], identity, 2, 1, 400, 200);
    expect(hit).toBeDefined();
    expect(hit?.distance).toBeCloseTo(3, 6);
    expect(hit?.uv[0]).toBeCloseTo(0.75, 6);
    expect(hit?.uv[1]).toBeCloseTo(0.25, 6);
    expect(hit?.pixel[0]).toBeCloseTo(300, 5);
    expect(hit?.pixel[1]).toBeCloseTo(50, 5);

    // Ray outside quad bounds returns undefined.
    expect(raycastUiQuad([1.2, 0, 3], [0, 0, -1], identity, 2, 1, 400, 200)).toBeUndefined();
    // Back-face hit rejected unless doubleSided is true.
    expect(raycastUiQuad([0, 0, -3], [0, 0, 1], identity, 2, 1, 400, 200)).toBeUndefined();
    expect(raycastUiQuad([0, 0, -3], [0, 0, 1], identity, 2, 1, 400, 200, true)).toBeDefined();

    // Rotated 90 deg around Y (panel faces +X) and translated to (5, 2, 0).
    // Row-major 3x4 for Ry(+90 deg): [0, 0, 1, 5,  0, 1, 0, 2,  -1, 0, 0, 0]
    const rotY90: readonly number[] = [0, 0, 1, 5, 0, 1, 0, 2, -1, 0, 0, 0];
    const hitRot = raycastUiQuad([8, 2, 0], [-1, 0, 0], rotY90, 2, 1, 400, 200);
    expect(hitRot).toBeDefined();
    expect(hitRot?.distance).toBeCloseTo(3, 5);
    expect(hitRot?.uv[0]).toBeCloseTo(0.5, 5);
    expect(hitRot?.uv[1]).toBeCloseTo(0.5, 5);
  });
});
