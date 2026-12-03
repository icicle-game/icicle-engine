import { describe, expect, test } from "vitest";
import {
  createBoxMesh,
  createCapsuleMesh,
  createPlaneMesh,
  createSphereMesh,
} from "./primitives.ts";

describe("built-in procedural primitive meshes", () => {
  test("createBoxMesh builds valid 24-vertex, 12-triangle meshlet data with exact bounds", () => {
    const box = createBoxMesh(1, 2, 3);
    expect(box.positions.length).toBe(24 * 3);
    expect(box.normals.length).toBe(24 * 7);
    expect(box.clusterTriangles.length).toBe(12 * 3);
    expect(Array.from(box.bounds)).toEqual([-1, -2, -3, 1, 2, 3]);
    expect(box.sections[0]?.clusterCount).toBeGreaterThanOrEqual(1);
  });

  test("createSphereMesh partitions into clusters <= 64 vertices and <= 124 triangles", () => {
    const sphere = createSphereMesh(2, 24, 16);
    expect(sphere.bounds[0]).toBeCloseTo(-2, 4);
    expect(sphere.bounds[4]).toBeCloseTo(2, 4);
    const clusterCount = sphere.clusters.length / 4;
    expect(clusterCount).toBeGreaterThan(1);
    for (let c = 0; c < clusterCount; c++) {
      expect(sphere.clusters[c * 4 + 2]).toBeLessThanOrEqual(64);
      expect(sphere.clusters[c * 4 + 3]).toBeLessThanOrEqual(124);
    }
  });

  test("createPlaneMesh builds horizontal XZ plane facing +Y", () => {
    const plane = createPlaneMesh(10, 6, 2, 2);
    expect(Array.from(plane.bounds)).toEqual([-5, 0, -3, 5, 0, 3]);
    expect(plane.normals[1]).toBe(1);
  });

  test("createCapsuleMesh matches radius + halfHeight total Y extent", () => {
    const cap = createCapsuleMesh(0.4, 0.6, 16, 4);
    expect(cap.bounds[1]).toBeCloseTo(-1.0, 4);
    expect(cap.bounds[4]).toBeCloseTo(1.0, 4);
    expect(cap.bounds[0]).toBeCloseTo(-0.4, 4);
    expect(cap.bounds[3]).toBeCloseTo(0.4, 4);
  });
});
