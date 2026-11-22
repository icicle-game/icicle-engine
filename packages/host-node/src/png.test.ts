import { expect, test } from "vitest";
import { decodePng, encodePng, type RgbaImage } from "./png.ts";

test("an image survives encoding to PNG and decoding back", () => {
  const image: RgbaImage = {
    width: 3,
    height: 2,
    data: new Uint8Array([
      255, 0, 0, 255, 0, 255, 0, 128, 0, 0, 255, 0, 10, 20, 30, 40, 200, 100, 50, 255, 1, 2, 3, 4,
    ]),
  };
  const png = encodePng(image);
  expect([...png.subarray(0, 8)]).toEqual([137, 80, 78, 71, 13, 10, 26, 10]);
  expect(decodePng(png)).toEqual(image);
});

test("decodes a PNG from another encoder whose rows use the Sub and Paeth filters", () => {
  // 4×4 RGBA written by Pillow with optimize=True; pixel (x, y) follows the formula below.
  const png = Buffer.from(
    "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAJ0lEQVR42mNkYGD4b8PM8A2GWdiNGP6zMwvCMZKA0n92ZiV0AeP/AF0rEpNkOL5hAAAAAElFTkSuQmCC",
    "base64",
  );
  const expected: number[] = [];
  for (let y = 0; y < 4; y++) {
    for (let x = 0; x < 4; x++) {
      expected.push(
        (x * 60 + y * 7) % 256,
        (y * 50 + x * 3) % 256,
        (x * y * 17) % 256,
        255 - x * 10 - y,
      );
    }
  }
  const image = decodePng(png);
  expect([image.width, image.height]).toEqual([4, 4]);
  expect([...image.data]).toEqual(expected);
});

test("rejects a PNG that is not 8-bit RGBA", () => {
  // A 1×1 8-bit RGB PNG.
  const rgb = Buffer.from(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgZGIGAAAOAAfXb+R4AAAAAElFTkSuQmCC",
    "base64",
  );
  expect(() => decodePng(rgb)).toThrow(/8-bit RGBA/);
});
