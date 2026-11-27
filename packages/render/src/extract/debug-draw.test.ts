import type { Optional } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { type DebugShape, lineList, rangesFor } from "./debug-draw.ts";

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
