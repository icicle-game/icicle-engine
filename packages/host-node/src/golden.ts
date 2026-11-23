import { mkdir, readFile } from "node:fs/promises";
import { dirname } from "node:path";
import { writeWhole } from "./file-asset-source.ts";
import { decodePng, encodePng, type RgbaImage } from "./png.ts";

/** How far a screenshot may stray from its Golden Image. */
export interface Tolerance {
  /** A pixel differs when some channel is off by more than this fraction of 255; 2/255 by default. */
  readonly threshold?: number;
  /** The image matches while at most this fraction of its pixels differ; 0.005 by default. */
  readonly ratio?: number;
}

export interface Comparison {
  readonly match: boolean;
  /** Fraction of pixels past the threshold; 1 when the sizes differ. */
  readonly diffRatio: number;
  /** The largest channel difference of any pixel, as a fraction of 255. */
  readonly maxDelta: number;
  /** The actual image faded to grey, with differing pixels in red. */
  readonly diff: RgbaImage;
}

/** Compares `actual` with `expected` pixel by pixel. */
export function compareImages(
  actual: RgbaImage,
  expected: RgbaImage,
  // Tight enough that a 5% change to the sun fails, loose enough for lavapipe against SwiftShader.
  { threshold = 2 / 255, ratio = 0.005 }: Tolerance = {},
): Comparison {
  const pixels = actual.width * actual.height;
  const diff = new Uint8Array(pixels * 4);
  if (actual.width !== expected.width || actual.height !== expected.height) {
    for (let i = 0; i < pixels; i++) diff.set(red, i * 4);
    return { match: false, diffRatio: 1, maxDelta: 1, diff: { ...actual, data: diff } };
  }
  let differing = 0;
  let maxDelta = 0;
  for (let i = 0; i < pixels * 4; i += 4) {
    let delta = 0;
    for (let c = 0; c < 4; c++) {
      delta = Math.max(
        delta,
        Math.abs((actual.data[i + c] as number) - (expected.data[i + c] as number)),
      );
    }
    maxDelta = Math.max(maxDelta, delta / 255);
    if (delta / 255 > threshold) {
      differing++;
      diff.set(red, i);
    } else {
      const [r, g, b] = actual.data.subarray(i, i + 3) as unknown as [number, number, number];
      const faded = 255 - (255 - (0.299 * r + 0.587 * g + 0.114 * b)) * 0.3;
      diff.set([faded, faded, faded, 255], i);
    }
  }
  const diffRatio = pixels === 0 ? 0 : differing / pixels;
  return { match: diffRatio <= ratio, diffRatio, maxDelta, diff: { ...actual, data: diff } };
}

const red = [255, 0, 0, 255];

export interface GoldenOptions extends Tolerance {
  /** Replaces `compareImages`. */
  readonly compare?: (actual: RgbaImage, expected: RgbaImage, tolerance: Tolerance) => Comparison;
}

export interface GoldenResult {
  /** `updated` when ICICLE_UPDATE_GOLDEN=1 rewrote the Golden Image. */
  readonly status: "match" | "mismatch" | "missing" | "updated";
  readonly diffRatio: number;
  readonly maxDelta: number;
  /** `<name>.actual.png` beside the Golden Image, written unless it matched or was updated. */
  readonly actualPath?: string;
  /** `<name>.diff.png` beside the Golden Image, written on a mismatch. */
  readonly diffPath?: string;
}

/**
 * Compares `actual` with the Golden Image PNG at `golden`. With ICICLE_UPDATE_GOLDEN=1 it writes
 * `actual` as the new Golden Image instead.
 */
export async function expectGolden(
  actual: RgbaImage,
  golden: string,
  { compare = compareImages, ...tolerance }: GoldenOptions = {},
): Promise<GoldenResult> {
  const beside = (suffix: string) => golden.replace(/(\.png)?$/, `.${suffix}.png`);
  const write = async (path: string, image: RgbaImage) => {
    await mkdir(dirname(path), { recursive: true });
    await writeWhole(path, encodePng(image));
    return path;
  };
  if (process.env.ICICLE_UPDATE_GOLDEN === "1") {
    await write(golden, actual);
    return { status: "updated", diffRatio: 0, maxDelta: 0 };
  }
  const bytes = await readFile(golden).catch((e: NodeJS.ErrnoException) => {
    if (e.code === "ENOENT") return undefined;
    throw e;
  });
  if (!bytes) {
    return {
      status: "missing",
      diffRatio: 1,
      maxDelta: 1,
      actualPath: await write(beside("actual"), actual),
    };
  }
  const { match, diffRatio, maxDelta, diff } = compare(actual, decodePng(bytes), tolerance);
  if (match) return { status: "match", diffRatio, maxDelta };
  return {
    status: "mismatch",
    diffRatio,
    maxDelta,
    actualPath: await write(beside("actual"), actual),
    diffPath: await write(beside("diff"), diff),
  };
}
