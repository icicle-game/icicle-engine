import { expect, test } from "vitest";
import { hzbDimensions } from "./hzb.ts";

test("hzbDimensions rounds arbitrary viewport sizes down to conservative powers of two with full mip chain", () => {
  expect(hzbDimensions(1, 1)).toEqual({ width: 1, height: 1, mipLevelCount: 1 });
  expect(hzbDimensions(64, 64)).toEqual({ width: 64, height: 64, mipLevelCount: 7 });
  expect(hzbDimensions(1280, 720)).toEqual({ width: 1024, height: 512, mipLevelCount: 11 });
  expect(hzbDimensions(1920, 1080)).toEqual({ width: 1024, height: 1024, mipLevelCount: 11 });
  expect(hzbDimensions(100, 3)).toEqual({ width: 64, height: 2, mipLevelCount: 7 });
});
