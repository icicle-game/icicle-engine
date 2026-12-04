import { describe, expect, test } from "vitest";
import { volumeGizmoShapes } from "./volume-gizmo.ts";

const ID = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];

describe("volumeGizmoShapes", () => {
  test("builds box, sphere and capsule wireframes with domain colors and skips unbound volumes", () => {
    const shapes = volumeGizmoShapes(
      [
        {
          entity: 1,
          shape: "box",
          halfExtents: [2, 1, 3],
          radius: 1,
          halfHeight: 1,
          priority: 0,
          blendRadius: 1.5,
          weight: 1,
          channel: 1,
          enabled: true,
          unbound: false,
          matrix: ID,
          kinds: ["icicle.TriggerVolume"],
        },
        {
          entity: 2,
          shape: "sphere",
          halfExtents: [1, 1, 1],
          radius: 2,
          halfHeight: 1,
          priority: 0,
          blendRadius: 0,
          weight: 1,
          channel: 1,
          enabled: true,
          unbound: false,
          matrix: ID,
          kinds: ["icicle.AudioVolume"],
        },
        {
          entity: 3,
          shape: "capsule",
          halfExtents: [1, 1, 1],
          radius: 1,
          halfHeight: 2,
          priority: 0,
          blendRadius: 0,
          weight: 1,
          channel: 1,
          enabled: true,
          unbound: false,
          matrix: ID,
          kinds: ["icicle.PhysicsVolume"],
        },
        {
          entity: 4,
          shape: "box",
          halfExtents: [1, 1, 1],
          radius: 1,
          halfHeight: 1,
          priority: 0,
          blendRadius: 0,
          weight: 1,
          channel: 1,
          enabled: true,
          unbound: true,
          matrix: ID,
          kinds: ["icicle.PostProcess"],
        },
      ],
      new Set(),
    );
    // Box: 6 polylines (2 quads + 4 verticals), Sphere: 3 arcs, Capsule: 4 arcs + 4 struts, Unbound: 0.
    expect(shapes.length).toBe(6 + 3 + 8);
    expect(shapes.filter((s) => s.kind === "polyline").length).toBe(10);
    expect(shapes.filter((s) => s.kind === "arc").length).toBe(7);
  });

  test("adds outer blendRadius shell and thicker width when volume is selected, and dims disabled volumes", () => {
    const vol = {
      entity: 10,
      shape: "box" as const,
      halfExtents: [2, 2, 2] as const,
      radius: 1,
      halfHeight: 1,
      priority: 0,
      blendRadius: 1,
      weight: 1,
      channel: 1,
      enabled: true,
      unbound: false,
      matrix: ID,
      kinds: ["icicle.PostProcess"],
    };
    const unselected = volumeGizmoShapes([vol], new Set());
    const selected = volumeGizmoShapes([vol], new Set([10]));
    expect(selected.length).toBe(unselected.length * 2);
    expect(selected[0]?.kind).toBe("polyline");
    if (selected[0]?.kind === "polyline") {
      expect(selected[0].width).toBe(2);
    }

    const disabled = volumeGizmoShapes([{ ...vol, enabled: false }], new Set());
    expect(disabled[0]?.color[3]).toBeLessThan(unselected[0]?.color[3] ?? 1);
  });
});
