import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  type Optional,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { type DebugShape, debugDraw, lineList, rangesFor } from "./debug-draw.ts";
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

test("each Debug Draw layer gets its own range of the line list, drawn by the Views of its Windows or, without, by every View", () => {
  const { data, ranges } = lineList(
    new Map([
      ["everywhere", { shapes: [segment], windows: undefined }],
      ["gizmo/b", { shapes: [triangle], windows: new Set(["b"]) }],
      ["nowhere", { shapes: [segment], windows: new Set<string>() }],
    ]),
  );
  // 2 vertices for the segment, 6 for the closed triangle's three lines, 2 more for the last layer.
  expect(data.length / 8).toBe(10);
  const drawn = (window: Optional<string>) =>
    rangesFor(ranges, window).map(({ first, count }) => [first, count]);
  expect(drawn("main")).toEqual([[0, 2]]);
  expect(drawn("b")).toEqual([
    [0, 2],
    [2, 6],
  ]);
  expect(drawn(undefined)).toEqual([[0, 2]]);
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
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "windows.1", candidates: ["w2"] });
  await app.dispose();
});
