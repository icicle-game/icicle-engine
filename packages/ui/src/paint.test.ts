import { describe, expect, test } from "vitest";
import {
  backdropCapture,
  fitRadii,
  intersectClip,
  outlineRect,
  snapRect,
  snapShadow,
  snapStroke,
  UI_INSTANCE_BYTES,
  UiInstanceList,
} from "./paint.ts";

describe("device-pixel snapping", () => {
  test("each box edge rounds on its own so neighbours share an edge pixel", () => {
    // 10.3..20.6 logical at 1.25x: 12.875 -> 13, 25.75 -> 26.
    expect(snapRect(10.3, 0, 10.3, 4, 1.25)).toEqual([13, 0, 13, 5]);
    // The neighbour starting where the first ends starts on the same device pixel.
    const [x0, , w0] = snapRect(0, 0, 10.3, 4, 1.5);
    const [x1] = snapRect(10.3, 0, 7, 4, 1.5);
    expect(x0 + w0).toBe(x1);
    expect(snapRect(1, 1, 3, 3, 2)).toEqual([2, 2, 6, 6]);
  });

  test("a box with logical size that rounds to nothing still covers one device pixel", () => {
    expect(snapRect(4, 4, 0.2, 0.2, 1)).toEqual([4, 4, 1, 1]);
    expect(snapRect(4, 4, 0, 3, 1)).toEqual([4, 4, 0, 3]);
  });

  test("strokes round half values toward zero and never go below one device pixel", () => {
    const table: [number, number, number][] = [
      [0, 1.5, 0],
      [1, 1, 1],
      [1, 1.25, 1],
      [1, 1.5, 1],
      [1, 2, 2],
      [2, 1.25, 2],
      [2, 1.5, 3],
      [0.5, 1, 1],
      [1.5, 1, 1],
    ];
    for (const [w, s, device] of table) expect([w, s, snapStroke(w, s)]).toEqual([w, s, device]);
  });
});

describe("corner radii", () => {
  test("radii that overlap along a side shrink together, as in CSS", () => {
    // Top side 100 wide holds 80 + 40: everything scales by 100 / 120, then 66.7 caps at 50.
    expect(fitRadii([80, 40, 0, 0], 100, 200)).toEqual([50, (40 * 100) / 120, 0, 0]);
    expect(fitRadii([4, 8, 2, 0], 100, 100)).toEqual([4, 8, 2, 0]);
  });

  test("no radius exceeds half the shorter side", () => {
    expect(fitRadii([30, 0, 0, 0], 100, 20)).toEqual([10, 0, 0, 0]);
  });
});

describe("clips", () => {
  test("a clip inside a rounded clip keeps the outer radius only at corners they share", () => {
    const island = intersectClip(undefined, [0, 0, 100, 100], [8, 8, 8, 8]);
    const scroll = intersectClip(island, [0, 20, 100, 80], [0, 0, 0, 0]);
    expect(scroll).toEqual({ rect: [0, 20, 100, 80], radii: [0, 0, 8, 8] });
  });

  test("nested clips intersect exactly and the larger radius wins at a shared corner", () => {
    const outer = intersectClip(undefined, [10, 10, 50, 50], [4, 4, 4, 4]);
    expect(intersectClip(outer, [0, 10.4, 30, 100], [6, 0, 0, 0])).toEqual({
      rect: [10, 10.4, 20, 49.6],
      radii: [4, 0, 0, 4],
    });
    expect(intersectClip(outer, [10, 10, 20, 20], [6, 0, 0, 0]).radii).toEqual([6, 0, 0, 0]);
    expect(intersectClip(outer, [100, 0, 5, 5], [0, 0, 0, 0]).rect).toEqual([100, 10, 0, 0]);
  });
});

test("an outline grows the box by offset plus width and grows only its rounded corners", () => {
  expect(outlineRect([10, 10, 20, 20], [4, 0, 0, 0], 2, 1)).toEqual({
    rect: [7, 7, 26, 26],
    radii: [7, 0, 0, 0],
  });
});

describe("instance list", () => {
  test("packs each instance into 128 bytes with the kind and clip as integers in slot f", () => {
    const list = new UiInstanceList();
    list.rect([1, 2, 3, 4], [5, 6, 7, 8], [0.1, 0.2, 0.3, 0.4]);
    const clip = list.clip({ rect: [5, 6, 50, 60], radii: [2, 2, 2, 2] });
    list.segment([10, 11], [12, 13], 3, [1, 0, 0, 1], clip, true);
    expect(UI_INSTANCE_BYTES).toBe(128);
    expect(list.count).toBe(2);
    const f32 = new Float32Array(list.instances.buffer, 0, 64);
    const u32 = new Uint32Array(list.instances.buffer, 0, 64);
    expect([...f32.subarray(0, 12)].map((v) => Math.round(v * 10) / 10)).toEqual([
      1, 2, 3, 4, 5, 6, 7, 8, 0.1, 0.2, 0.3, 0.4,
    ]);
    // Slot f is floats 20..23: kind | flags << 8, clip index.
    expect([u32[20], u32[21]]).toEqual([0, 0]);
    expect([...f32.subarray(32, 36)]).toEqual([10, 11, 12, 13]);
    expect([u32[52], u32[53]]).toEqual([4 | (1 << 8), 1]);
    expect(f32[56]).toBe(3);
    // Clip 0 means none; clip 1 holds its edges and radii.
    expect([...list.clips.subarray(8, 16)]).toEqual([5, 6, 55, 66, 2, 2, 2, 2]);
  });

  test("draws break only where the image texture changes", () => {
    const list = new UiInstanceList();
    const a = { label: "a" } as GPUTexture;
    const b = { label: "b" } as GPUTexture;
    const white: [number, number, number, number] = [1, 1, 1, 1];
    list.rect([0, 0, 1, 1], [0, 0, 0, 0], white);
    list.image([0, 0, 1, 1], a);
    list.glyph([0, 0, 1, 1], [0, 0, 1, 1], white);
    list.image([0, 0, 1, 1], a);
    list.image([0, 0, 1, 1], b);
    list.rect([0, 0, 1, 1], [0, 0, 0, 0], white);
    expect(list.batches.map(({ first, count, texture }) => [first, count, texture])).toEqual([
      [0, 4, a],
      [4, 2, b],
    ]);
    list.reset();
    expect([list.count, list.batches.length]).toEqual([0, 0]);
  });
});

describe("shadows", () => {
  const box = [10, 10, 40, 20] as const;
  const radii = [4, 4, 4, 0] as const;
  const black = [0, 0, 0, 0.5] as const;
  const slots = (list: UiInstanceList, i = 0) => {
    const f32 = list.instances.subarray(i * 32, i * 32 + 32);
    return (slot: number) => [...f32.subarray(slot * 4, slot * 4 + 4)];
  };

  test("offset and spread snap to whole device pixels and blur only scales", () => {
    expect(snapShadow({ x: 0.5, y: 1, blur: 2.5, spread: 1, color: black }, 1.5)).toEqual({
      x: 1,
      y: 2,
      blur: 3.75,
      spread: 2,
      color: black,
      inset: false,
    });
  });

  test("a drop shadow blurs the box moved and grown by spread, cut out under the box", () => {
    const list = new UiInstanceList();
    list.shadow(box, radii, { x: 0, y: 4, blur: 12, spread: 2, color: black, inset: false });
    const slot = slots(list);
    expect(slot(0)).toEqual([8, 12, 44, 24]);
    // Rounded corners grow with the spread; a square corner stays square.
    expect(slot(1)).toEqual([6, 6, 6, 0]);
    expect(slot(4)).toEqual([...box]);
    expect(slot(6)).toEqual([...radii]);
    // sigma = blur / 2; the quad reaches 3 sigma past the shape.
    expect(slot(7)).toEqual([6, 0, 0, 0]);
    expect(slot(3)).toEqual([8 - 18, 12 - 18, 44 + 36, 24 + 36]);
  });

  test("an inset shadow blurs a hole shrunk by spread and moved by the offset, inside the box", () => {
    const list = new UiInstanceList();
    list.shadow(box, radii, { x: 0, y: 2, blur: 4, spread: 3, color: black, inset: true });
    const slot = slots(list);
    expect(new Uint32Array(list.instances.buffer)[20]).toBe(3 | (1 << 8));
    expect(slot(0)).toEqual([...box]);
    expect(slot(1)).toEqual([...radii]);
    expect(slot(4)).toEqual([13, 15, 34, 14]);
    expect(slot(6)).toEqual([1, 1, 1, 0]);
    expect(slot(3)).toEqual([...box]);
  });
});

describe("gradients", () => {
  const red = [1, 0, 0, 1] as const;
  const halfBlue = [0, 0, 1, 0.5] as const;
  const square = [0, 0, 0, 0] as const;
  const round = (values: Float32Array) => [...values].map((v) => Math.round(v * 1e4) / 1e4);

  test("a linear gradient runs through the box at its CSS angle with premultiplied Oklab stops", () => {
    const list = new UiInstanceList();
    list.rect([10, 20, 100, 50], square, {
      kind: "linear",
      angle: 90,
      stops: [
        { offset: 0, color: red },
        { offset: 1, color: halfBlue },
      ],
    });
    const u32 = new Uint32Array(list.instances.buffer, 0, 32);
    // Fill mode 1 (linear) with dithering (bit 3); stops 0 and 1.
    expect([u32[20], u32[22], u32[23]]).toEqual([(1 | 8) << 8, 0, 2]);
    expect(round(list.instances.subarray(24, 28))).toEqual([10, 45, 110, 45]);
    // Each stop is a color slot and an offset slot; Ottosson's values for red and blue.
    expect(round(list.stops)).toEqual([
      0.628, 0.2249, 0.1258, 1, 0, 0, 0, 0, 0.226, -0.0162, -0.1558, 0.5, 1, 0, 0, 0,
    ]);
  });

  test("a diagonal gradient line spans the box's projection, as in CSS", () => {
    const list = new UiInstanceList();
    list.rect([10, 20, 100, 50], square, {
      kind: "linear",
      angle: 45,
      stops: [{ offset: 0, color: red }],
    });
    // Length 100 sin 45 + 50 cos 45 about the center (60, 45), pointing up and right.
    expect(round(list.instances.subarray(24, 28))).toEqual([22.5, 82.5, 97.5, 7.5]);
  });

  test("a radial sRGB gradient packs center and radii in device pixels after earlier stops", () => {
    const list = new UiInstanceList();
    list.rect([0, 0, 4, 4], square, {
      kind: "linear",
      angle: 0,
      stops: [{ offset: 0, color: red }],
    });
    list.rect([10, 20, 100, 50], square, {
      kind: "radial",
      center: [0.5, 0.5],
      radius: [0.5, 1],
      space: "srgb",
      stops: [
        { offset: 0.25, color: halfBlue },
        { offset: 1, color: red },
      ],
    });
    const u32 = new Uint32Array(list.instances.buffer, 128, 32);
    expect([u32[20], u32[22], u32[23]]).toEqual([(2 | 4 | 8) << 8, 1, 2]);
    expect(round(list.instances.subarray(32 + 24, 32 + 28))).toEqual([60, 45, 50, 50]);
    expect(round(list.stops.subarray(8))).toEqual([
      0, 0, 0.5, 0.5, 0.25, 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 0,
    ]);
  });
});

describe("backdrop blur", () => {
  const fill = [0.2, 0.2, 0.2, 1] as const;
  const square = [0, 0, 0, 0] as const;

  test("the first backdrop breaks the draws once; later ones reuse its snapshot", () => {
    const list = new UiInstanceList();
    list.rect([0, 0, 200, 100], square, fill);
    list.backdrop([10, 10, 40, 20], square, 12);
    list.rect([10, 10, 40, 20], square, fill);
    list.backdrop([100, 50, 30, 30], square, 6);
    list.rect([100, 50, 30, 30], square, fill);
    expect(list.batches.map(({ first, count }) => [first, count])).toEqual([
      [0, 1],
      [1, 4],
    ]);
    // The union of the blurred boxes, at the largest radius.
    expect(list.backdropArea).toEqual({ first: 1, rect: [10, 10, 120, 70], radius: 12 });
    list.reset();
    expect(list.backdropArea).toBeUndefined();
  });

  test("the snapshot covers the blurred boxes plus 3 sigma inside the view", () => {
    // sigma = radius / 2, so 12 px reach 18 px further; the left and top edges hit the view.
    expect(backdropCapture({ first: 0, rect: [10, 10, 120, 70], radius: 12 }, 140, 200)).toEqual({
      rect: [0, 0, 140, 98],
      levels: 3,
    });
  });

  test("the pyramid has ceil(log2(radius / 2)) levels, from 1 to 6", () => {
    const levels = (radius: number) =>
      backdropCapture({ first: 0, rect: [0, 0, 10, 10], radius }, 100, 100).levels;
    expect([2, 12, 18, 64, 1000].map(levels)).toEqual([1, 3, 4, 5, 6]);
  });
});
