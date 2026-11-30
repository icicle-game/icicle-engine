import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  type Optional,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { type DebugShape, debugDraw, debugGeometry, rangesFor } from "./debug-draw.ts";
import { createRenderViews, RenderViews, RenderViewsPlugin } from "./views.ts";

const segment: DebugShape = {
  kind: "polyline",
  points: [
    [0, 0, 0],
    [1, 0, 0],
  ],
  color: [1, 1, 1, 1],
};
const triangle: DebugShape = {
  ...segment,
  points: [
    [0, 0, 0],
    [1, 0, 0],
    [0, 1, 0],
  ],
  closed: true,
};

test("each Debug Draw layer gets its own ranges of the vertex list, drawn by the Views of its Windows or, without, by every View", () => {
  const { data, ranges } = debugGeometry(
    new Map([
      ["everywhere", { shapes: [segment], windows: undefined }],
      ["gizmo/b", { shapes: [triangle], windows: new Set(["b"]) }],
      ["nowhere", { shapes: [segment], windows: new Set<string>() }],
    ]),
  );
  // 2 vertices for the segment, 6 for the closed triangle's three lines, 2 more for the last layer.
  expect(data.length / 12).toBe(10);
  const drawn = (window: Optional<string>) =>
    rangesFor(ranges, window).map(({ lines }) => [lines.first, lines.count]);
  expect(drawn("main")).toEqual([[0, 2]]);
  expect(drawn("b")).toEqual([
    [0, 2],
    [2, 6],
  ]);
  expect(drawn(undefined)).toEqual([[0, 2]]);
});

test("wide lines and meshes go to the triangle list after every hairline: a quad per segment, a triangle per three indices", () => {
  const quad: DebugShape = {
    kind: "mesh",
    positions: [
      [0, 0, 0],
      [1, 0, 0],
      [1, 1, 0],
      [0, 1, 0],
    ],
    indices: [0, 1, 2, 0, 2, 3],
    color: [1, 0, 0, 1],
  };
  const { data, ranges } = debugGeometry(
    new Map([
      ["a", { shapes: [{ ...triangle, width: 3 }, segment], windows: undefined }],
      ["b", { shapes: [quad, segment], windows: undefined }],
    ]),
  );
  const parts = ranges.map(({ lines, triangles }) => [
    [lines.first, lines.count],
    [triangles.first, triangles.count],
  ]);
  // 4 hairline vertices in all, then 3 quads of 6 vertices, then the mesh's 6.
  expect(parts).toEqual([
    [
      [0, 2],
      [4, 18],
    ],
    [
      [2, 2],
      [22, 6],
    ],
  ]);
  expect(data.length / 12).toBe(28);
  // The mesh's fifth vertex is position 2, at no offset.
  expect([...data.subarray(26 * 12, 26 * 12 + 3)]).toEqual([1, 1, 0]);
  expect(data[26 * 12 + 11]).toBe(0);
  // A wide line's vertices move half its width sideways.
  expect(Math.abs(data[4 * 12 + 11] as number)).toBe(1.5);
});

const texture = (width: number, height: number) => ({ width, height }) as GPUTexture;

test("render.debug_draw checks RenderViews and validates Windows against it", async () => {
  const DebugDraw = definePlugin({
    name: "icicle.debugDrawTest",
    requires: [RenderViewsPlugin],
    register: [debugDraw().method],
  });
  const app = createApp({ plugins: [InspectionPlugin, DebugDraw] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));

  await expect(
    client.call("render.debug_draw", { layer: "gizmo", shapes: [segment] }),
  ).rejects.toMatchObject({
    kind: "icicle.bad_state",
    message: "The App renders nothing: its Host has no GPU.",
  });

  app.world.insertResource(
    RenderViews,
    createRenderViews({
      windows: new Map([
        ["main", texture(4, 2)],
        ["w2", texture(2, 2)],
      ]),
      paths: [{ id: "icicle.forwardPlus", features: [] }],
    }),
  );
  await expect(
    client.call("render.debug_draw", { layer: "gizmo", shapes: [segment], windows: ["w2"] }),
  ).resolves.toEqual({});
  await expect(
    client.call("render.debug_draw", {
      layer: "gizmo",
      shapes: [segment],
      windows: ["main", "w3"],
    }),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "windows[1]", candidates: ["w2"] });

  const corners = [
    [0, 0, 0],
    [1, 0, 0],
    [0, 1, 0],
  ];
  const mesh = (shape: object) =>
    client.call("render.debug_draw", {
      layer: "gizmo",
      shapes: [segment, { kind: "mesh", positions: corners, color: [1, 0, 0, 1], ...shape }],
    });
  await expect(mesh({})).resolves.toEqual({});
  await expect(mesh({ indices: [0, 1, 2, 2, 1, 0] })).resolves.toEqual({});
  await expect(mesh({ indices: [0, 1, 3] })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "shapes[1].indices[2]",
  });
  await expect(mesh({ indices: [0, 1] })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "shapes[1].indices",
  });
  await expect(mesh({ positions: corners.slice(0, 2) })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "shapes[1].positions",
  });
  await expect(
    client.call("render.debug_draw", { layer: "gizmo", shapes: [{ ...segment, width: 0 }] }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params" });
  await app.dispose();
});
