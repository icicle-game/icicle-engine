import { expect, test } from "vitest";
import { type ClipData, deleteKeys, insertKeys, moveKeys } from "./keys.ts";

/** Channel 0 moves along X with keys at 0, 0.5 and 1 s; channel 1 steps a weight at 0 and 1 s. */
const clip: ClipData = {
  duration: 1,
  channels: [
    {
      target: 1,
      path: "translation",
      interpolation: "linear",
      times: [0, 0.5, 1],
      values: [0, 0, 0, 1, 0, 0, 2, 0, 0],
    },
    { target: 2, path: "Light.intensity", interpolation: "step", times: [0, 1], values: [5, 9] },
  ],
};

test("moving keys shifts their times by the drag snapped to frames, carrying their values, and answers where they went", () => {
  const moved = moveKeys(clip, [{ channel: 0, index: 1 }], 0.12);
  // 0.5 + 0.12 = 0.62, nearest frame 19/30.
  expect(moved.clip.channels[0]?.times).toEqual([0, 19 / 30, 1]);
  expect(moved.clip.channels[0]?.values).toEqual(clip.channels[0]?.values);
  expect(moved.keys).toEqual([{ channel: 0, index: 1 }]);
  expect(moved.clip.channels[1]).toBe(clip.channels[1]);
});

test("a key moved past another reorders its channel with its values, and one moved onto another replaces it", () => {
  const past = moveKeys(clip, [{ channel: 0, index: 0 }], 0.8);
  expect(past.clip.channels[0]?.times).toEqual([0.5, 0.8, 1]);
  expect(past.clip.channels[0]?.values).toEqual([1, 0, 0, 0, 0, 0, 2, 0, 0]);
  expect(past.keys).toEqual([{ channel: 0, index: 1 }]);

  const onto = moveKeys(clip, [{ channel: 0, index: 0 }], 0.5);
  expect(onto.clip.channels[0]?.times).toEqual([0.5, 1]);
  expect(onto.clip.channels[0]?.values).toEqual([0, 0, 0, 2, 0, 0]);
  expect(onto.keys).toEqual([{ channel: 0, index: 0 }]);
});

test("keys stop at 0, and a key moved past the end makes the clip longer", () => {
  const early = moveKeys(clip, [{ channel: 1, index: 0 }], -3);
  expect(early.clip.channels[1]?.times).toEqual([0, 1]);
  const late = moveKeys(clip, [{ channel: 1, index: 1 }], 1);
  expect(late.clip.channels[1]?.times).toEqual([0, 2]);
  expect(late.clip.duration).toBe(2);
});

test("deleting keys removes their times and values, and a channel left with none goes", () => {
  const left = deleteKeys(clip, [
    { channel: 0, index: 1 },
    { channel: 1, index: 0 },
    { channel: 1, index: 1 },
  ]);
  expect(left.channels).toEqual([
    {
      target: 1,
      path: "translation",
      interpolation: "linear",
      times: [0, 1],
      values: [0, 0, 0, 2, 0, 0],
    },
  ]);
  expect(left.duration).toBe(1);
});

test("inserting keys puts each channel's value at the time in order, replacing a key already there; a cubic key gets flat tangents", () => {
  const added = insertKeys(clip, [0, 1], 0.25, [[0.5, 0, 0], [7]]);
  expect(added.channels[0]?.times).toEqual([0, 0.25, 0.5, 1]);
  expect(added.channels[0]?.values).toEqual([0, 0, 0, 0.5, 0, 0, 1, 0, 0, 2, 0, 0]);
  expect(added.channels[1]?.times).toEqual([0, 0.25, 1]);
  expect(added.channels[1]?.values).toEqual([5, 7, 9]);

  const replaced = insertKeys(clip, [1], 1, [[4]]);
  expect(replaced.channels[1]?.values).toEqual([5, 4]);

  const cubic: ClipData = {
    duration: 1,
    channels: [
      { target: 3, path: "scale", interpolation: "cubicSpline", times: [0], values: [1, 2, 3] },
    ],
  };
  // One number per item here: in-tangent 1, value 2, out-tangent 3.
  expect(insertKeys(cubic, [0], 1, [[8]]).channels[0]?.values).toEqual([1, 2, 3, 0, 8, 0]);
});
