import { expect, test } from "vitest";
import { frameAll, rulerTicks, snap, timeToX, xToTime, zoomAt } from "./time.ts";

test("a time and its x map both ways through the view's start and pixels per second", () => {
  const view = { start: 0.5, scale: 200 };
  expect(timeToX(view, 0.5)).toBe(0);
  expect(timeToX(view, 1.5)).toBe(200);
  expect(xToTime(view, 100)).toBe(1);
  expect(xToTime(view, timeToX(view, 2.25))).toBe(2.25);
});

test("snap rounds a time to the nearest frame of 30 a second, or of the rate given", () => {
  expect(snap(0.51)).toBe(0.5);
  expect(snap(0.52)).toBeCloseTo(16 / 30, 12);
  expect(snap(0.24, 4)).toBe(0.25);
  expect(snap(-0.01)).toBe(0);
});

test("zooming keeps the time under the pointer where it is, and stops at the zoom limits", () => {
  const view = { start: 0, scale: 100 };
  const zoomed = zoomAt(view, 150, 2);
  expect(zoomed.scale).toBe(200);
  expect(xToTime(zoomed, 150)).toBeCloseTo(1.5, 12);
  expect(zoomAt(view, 0, 1e9).scale).toBe(zoomAt(view, 0, 1e12).scale);
  expect(zoomAt(view, 0, 1e-9).scale).toBe(zoomAt(view, 0, 1e-12).scale);
});

test("framing all fits the clip's whole duration in the width with a margin each side", () => {
  const view = frameAll(2, 1000);
  expect(timeToX(view, 0)).toBeGreaterThan(0);
  expect(timeToX(view, 2)).toBeLessThan(1000);
  expect(timeToX(view, 0) + timeToX(view, 2)).toBeCloseTo(1000, 6);
  expect(frameAll(0, 1000).scale).toBeGreaterThan(0);
});

test("the ruler's ticks step by whole frames at least 8 px apart, with a labelled major tick at least 48 px apart", () => {
  // 300 px a second at 30 frames a second: a frame is 10 px.
  const ticks = rulerTicks({ start: 0, scale: 300 }, 100);
  expect(ticks.map((t) => t.frame)).toEqual([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
  expect(ticks.filter((t) => t.major).map((t) => t.frame)).toEqual([0, 5, 10]);
  // 30 px a second: a frame is 1 px, so minor ticks are 10 frames (10 px) and majors 60 (60 px).
  const far = rulerTicks({ start: 0, scale: 30 }, 130);
  expect(far.map((t) => t.frame)).toEqual([
    0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130,
  ]);
  expect(far.filter((t) => t.major).map((t) => t.frame)).toEqual([0, 60, 120]);
  // A view scrolled into the clip starts at the first tick at or after its left edge.
  expect(rulerTicks({ start: 0.25, scale: 300 }, 20).map((t) => t.frame)).toEqual([8, 9]);
});
