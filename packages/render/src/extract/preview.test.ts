import { expect, test } from "vitest";
import { straightAlpha } from "./preview.ts";

test("straightAlpha divides premultiplied colors by their alpha in linear light and gives transparent pixels the color beside them", () => {
  // A 3 x 1 row: half-covered white (linear 0.5 encodes as 188), opaque red, transparent black.
  const image = {
    width: 3,
    height: 1,
    data: new Uint8Array([188, 188, 188, 128, 255, 0, 0, 255, 0, 0, 0, 0]),
  };
  expect([...straightAlpha(image).data]).toEqual([
    255, 255, 255, 128, 255, 0, 0, 255, 255, 0, 0, 0,
  ]);
});

test("a transparent pixel with nothing visible around it stays transparent black", () => {
  const image = { width: 2, height: 1, data: new Uint8Array(8) };
  expect([...straightAlpha(image).data]).toEqual([0, 0, 0, 0, 0, 0, 0, 0]);
});
