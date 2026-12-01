import type { Nullable, Optional } from "@icicle-engine/core";
import type { BakedMeshSdf } from "@icicle-engine/render";
import { bakeMeshSdfs, type MeshSdfBakeOptions } from "./bake-sdf.ts";
import { readBytes } from "./import-wasm.ts";

/** A seeded generator of unsigned 32-bit numbers. */
export function random(seed: number): () => number {
  let s = seed >>> 0 || 1;
  return () => {
    s ^= s << 13;
    s ^= s >>> 17;
    s ^= s << 5;
    s >>>= 0;
    return s;
  };
}

export async function sha256(...parts: readonly Uint8Array[]): Promise<string> {
  const all = new Uint8Array(await new Blob(parts as Uint8Array<ArrayBuffer>[]).arrayBuffer());
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", all));
  return Array.from(digest.subarray(0, 8), (b) => b.toString(16).padStart(2, "0")).join("");
}

const be32 = (n: number): number[] => [n >>> 24, (n >>> 16) & 255, (n >>> 8) & 255, n & 255];
export const ascii = (s: string): number[] => [...s].map((c) => c.charCodeAt(0));

export async function deflate(bytes: Uint8Array): Promise<Uint8Array> {
  const stream = new Blob([bytes as Uint8Array<ArrayBuffer>])
    .stream()
    .pipeThrough(new CompressionStream("deflate"));
  return new Uint8Array(await new Response(stream).arrayBuffer());
}

export interface PngParts {
  readonly width: number;
  readonly height: number;
  readonly depth?: Optional<number>;
  /** 0 gray, 2 RGB, 3 palette, 4 gray and alpha, 6 RGBA. */
  readonly type?: Optional<number>;
  readonly interlace?: Optional<number>;
  readonly palette?: Optional<readonly number[]>;
  readonly transparency?: Optional<readonly number[]>;
  /** The chunks the pixels are split over. */
  readonly chunks?: Optional<number>;
  /** The filtered rows; seeded bytes under every filter type in turn when absent. */
  readonly rows?: Optional<Uint8Array>;
  /** The compressed rows; compressed from `rows` when absent. */
  readonly data?: Optional<Uint8Array>;
}

/** The CRCs are zero: no decoder here reads them. */
export function pngChunk(type: string, data: ArrayLike<number>): Uint8Array {
  return Uint8Array.from([...be32(data.length), ...ascii(type), ...Array.from(data), 0, 0, 0, 0]);
}

export const pngSignature: readonly number[] = [137, 80, 78, 71, 13, 10, 26, 10];

export const pngHeader = (p: PngParts): Uint8Array =>
  pngChunk("IHDR", [
    ...be32(p.width),
    ...be32(p.height),
    p.depth ?? 8,
    p.type ?? 6,
    0,
    0,
    p.interlace ?? 0,
  ]);

/** The bytes and pixel rows of each pass, one pass when not interlaced. */
function passes(p: PngParts): [bytes: number, rows: number][] {
  const bits = (p.depth ?? 8) * ([1, 0, 3, 1, 2, 0, 4][p.type ?? 6] as number);
  const grid = p.interlace
    ? [
        [0, 0, 8, 8],
        [4, 0, 8, 8],
        [0, 4, 4, 8],
        [2, 0, 4, 4],
        [0, 2, 2, 4],
        [1, 0, 2, 2],
        [0, 1, 1, 2],
      ]
    : [[0, 0, 1, 1]];
  return grid.flatMap(([x = 0, y = 0, dx = 1, dy = 1]) => {
    const w = Math.ceil((p.width - x) / dx);
    const h = Math.ceil((p.height - y) / dy);
    return w > 0 && h > 0 ? [[Math.ceil((w * bits) / 8), h] as [number, number]] : [];
  });
}

/** Any bytes under any filter decode, so seeded ones make every case; runs of them compress. */
export function pngRows(p: PngParts, seed: number): Uint8Array {
  const next = random(seed);
  const parts = passes(p);
  const rows = new Uint8Array(parts.reduce((n, [bytes, count]) => n + (bytes + 1) * count, 0));
  let at = 0;
  let row = 0;
  let value = 0;
  for (const [bytes, count] of parts) {
    for (let y = 0; y < count; y++) {
      rows[at++] = row++ % 5;
      for (let x = 0; x < bytes; x++) {
        if (x % 5 === 0) value = next() >>> 13;
        rows[at++] = value;
      }
    }
  }
  return rows;
}

export async function png(
  p: PngParts,
  seed: number = p.width * 31 + p.height,
): Promise<Uint8Array> {
  const data = p.data ?? (await deflate(p.rows ?? pngRows(p, seed)));
  const size = Math.ceil(data.length / (p.chunks ?? 1));
  const parts = [
    Uint8Array.from(pngSignature),
    pngHeader(p),
    ...(p.palette ? [pngChunk("PLTE", p.palette)] : []),
    ...(p.transparency ? [pngChunk("tRNS", p.transparency)] : []),
    ...Array.from({ length: p.chunks ?? 1 }, (_, i) =>
      pngChunk("IDAT", data.subarray(i * size, (i + 1) * size)),
    ),
    pngChunk("IEND", []),
  ];
  return new Uint8Array(await new Blob(parts as Uint8Array<ArrayBuffer>[]).arrayBuffer());
}

const palette = (entries: number): number[] => {
  const next = random(entries);
  return Array.from({ length: entries * 3 }, () => next() >>> 24);
};

// Written by libjpeg-turbo.
const jpegFiles = [
  "24x48-420",
  "420-optimized",
  "420-progressive-restarts",
  "420-progressive",
  "420-restarts",
  "420-worst",
  "420",
  "422",
  "444-best",
  "444-progressive",
  "444",
  "64-420",
  "64-422",
  "cmyk-progressive",
  "cmyk",
  "gray-progressive",
  "gray",
] as const;

export const readJpeg = (name: string): Promise<Uint8Array> =>
  readBytes(new URL(`../test/jpeg/${name}.jpg`, import.meta.url));

/** A copy with the bytes at the first `find` at or after `from` replaced. */
export function patch(
  bytes: Uint8Array,
  find: readonly number[],
  offset: number,
  values: readonly number[],
): Uint8Array {
  const out = Uint8Array.from(bytes);
  for (let i = 0; i + find.length <= out.length; i++) {
    if (find.every((v, k) => out[i + k] === v)) {
      out.set(values, i + offset);
      return out;
    }
  }
  throw new Error("Nothing to patch.");
}

/** The same JPEG with other sampling factors, of as many blocks per MCU and as many MCUs. */
const resample = (jpeg: Uint8Array, ...factors: number[]): Uint8Array =>
  factors.reduce((out, f, i) => patch(out, [0xff, 0xc0], 11 + i * 3, [f]), jpeg);

/** The first marker segment of a type: its start and its end. */
export function segment(jpeg: Uint8Array, marker: number): [start: number, end: number] {
  let at = 2;
  while (at + 4 <= jpeg.length) {
    const end = at + 2 + (((jpeg[at + 2] as number) << 8) | (jpeg[at + 3] as number));
    if (jpeg[at + 1] === marker) return [at, end];
    at = end;
  }
  throw new Error(`No marker ${marker.toString(16)}.`);
}

const concat = (...parts: (ArrayLike<number> & Iterable<number>)[]): Uint8Array =>
  Uint8Array.from(parts.flatMap((p) => [...p]));

/** The same JPEG with its first quantization table written as 16-bit values. */
function wideTable(jpeg: Uint8Array): Uint8Array {
  const [start] = segment(jpeg, 0xdb);
  const table = [...jpeg.subarray(start + 5, start + 69)].flatMap((v) => [v >> 4, (v * 16) & 255]);
  return concat(
    jpeg.subarray(0, start),
    [0xff, 0xdb, 0, 131, 0x10, ...table],
    jpeg.subarray(start + 69),
  );
}

/** A baseline JPEG of three components, each the gray one's, in a scan of its own. */
function scanPerComponent(gray: Uint8Array): Uint8Array {
  const [sof, afterSof] = segment(gray, 0xc0);
  const [sos, afterSos] = segment(gray, 0xda);
  const size = gray.subarray(sof + 4, sof + 9);
  const scan = gray.subarray(afterSos, gray.length - 2);
  return concat(
    gray.subarray(0, sof),
    [0xff, 0xc0, 0, 17, ...size, 3, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0],
    gray.subarray(afterSof, sos),
    ...[1, 2, 3].flatMap((id) => [[0xff, 0xda, 0, 8, 1, id, 0, 0, 63, 0], scan]),
    [0xff, 0xd9],
  );
}

/** Small images of every kind the Importer takes. */
export async function imageCorpus(): Promise<Record<string, Uint8Array>> {
  const out: Record<string, Uint8Array> = {};
  for (const [type, depths] of [
    [0, [8, 16]],
    [2, [8, 16]],
    [3, [1, 2, 4, 8]],
    [4, [8, 16]],
    [6, [8, 16]],
  ] as const) {
    for (const depth of depths) {
      const colors = type === 3 ? { palette: palette(2 ** depth) } : {};
      const size = { width: 37, height: 29, type, depth, ...colors };
      out[`png-${type}-${depth}`] = await png(size);
      if (depth >= 8) {
        out[`png-${type}-${depth}-interlaced`] = await png({ ...size, interlace: 1, chunks: 3 });
      }
    }
  }
  const paletted = { width: 23, height: 9, type: 3, palette: palette(256) };
  out["png-palette-alpha"] = await png({ ...paletted, transparency: palette(30) });
  out["png-palette-alpha-1"] = await png({
    ...{ width: 17, height: 5, type: 3, depth: 1, palette: palette(2) },
    transparency: [7],
  });
  out["png-rgb-color-key"] = await png({
    ...{ width: 9, height: 9, type: 2 },
    transparency: [0, 1, 0, 2, 0, 3],
  });
  out["png-gray-key"] = await png({
    ...{ width: 21, height: 13, type: 0, depth: 2, interlace: 1 },
    transparency: [0, 1],
  });
  out["png-rgb-16-key"] = await png({
    ...{ width: 3, height: 1, type: 2, depth: 16 },
    rows: Uint8Array.of(0, ...[1, 2, 3, 4, 5, 6], ...[1, 2, 3, 4, 5, 7], ...[1, 2, 3, 4, 5, 6]),
    transparency: [1, 2, 3, 4, 5, 6],
  });
  out["png-1x1"] = await png({ width: 1, height: 1 });
  out["png-1x300"] = await png({ width: 1, height: 300, type: 2 });
  out["png-1x1-interlaced"] = await png({ width: 1, height: 1, interlace: 1 });
  out["png-3x5-interlaced"] = await png({ width: 3, height: 5, type: 4, interlace: 1 });

  for (const name of jpegFiles) {
    out[`jpeg-${name}`] = await readJpeg(name);
  }
  const of = (name: (typeof jpegFiles)[number]) => out[`jpeg-${name}`] as Uint8Array;
  out["jpeg-411"] = resample(of("64-420"), 0x41, 0x11, 0x11);
  out["jpeg-tall-411"] = resample(of("64-420"), 0x14, 0x11, 0x11);
  out["jpeg-440"] = resample(of("64-422"), 0x12, 0x11, 0x11);
  out["jpeg-chroma-larger"] = resample(of("64-422"), 0x11, 0x21, 0x11);
  out["jpeg-thirds"] = resample(of("24x48-420"), 0x13, 0x12, 0x11);
  out["jpeg-ycck"] = patch(of("cmyk"), ascii("Adobe"), 11, [2]);
  out["jpeg-adobe-rgb"] = concat(
    [0xff, 0xd8, 0xff, 0xee, 0, 14, ...ascii("Adobe"), 0, 100, 0, 0, 0, 0, 0],
    of("444").subarray(2),
  );
  const progressive = of("444-progressive");
  out["jpeg-rgb"] = concat(
    [0xff, 0xd8, 0xff, 0xee, 0, 14, ...ascii("Adobe"), 0, 100, 0, 0, 0, 0, 0],
    progressive.subarray(segment(progressive, 0xe0)[1]),
  );
  out["jpeg-16-bit-table"] = wideTable(of("420"));
  out["jpeg-scan-per-component"] = scanPerComponent(of("gray"));
  out["jpeg-fill-bytes"] = concat([0xff, 0xd8, 0xff, 0xff, 0xff], of("444").subarray(2));
  return out;
}

export interface CorpusMesh {
  readonly positions: Float32Array;
  readonly indices: Uint32Array;
  readonly uvs?: Optional<Float32Array>;
  readonly resolution?: Optional<number | "auto">;
}

/** A closed UV sphere whose radius `radius(x, y, z)` gives, with a UV seam. */
export function sphere(
  rings: number,
  segments: number,
  radius: (x: number, y: number, z: number) => number = () => 1,
): CorpusMesh & { readonly uvs: Float32Array } {
  const positions: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  for (let j = 0; j <= rings; j++) {
    for (let i = 0; i <= segments; i++) {
      const a = ((i % segments) / segments) * 2 * Math.PI;
      const b = (j / rings) * Math.PI;
      const s = j === 0 || j === rings ? 0 : Math.sin(b);
      const [x, y, z] = [s * Math.cos(a), Math.cos(b), s * Math.sin(a)];
      const r = radius(x, y, z);
      positions.push(x * r, y * r, z * r);
      uvs.push(i / segments, j / rings);
    }
  }
  for (let j = 0; j < rings; j++) {
    for (let i = 0; i < segments; i++) {
      const a = j * (segments + 1) + i;
      const c = a + segments + 1;
      if (j > 0) indices.push(a, a + 1, c);
      if (j < rings - 1) indices.push(a + 1, c + 1, c);
    }
  }
  return {
    positions: Float32Array.from(positions),
    uvs: Float32Array.from(uvs),
    indices: Uint32Array.from(indices),
  };
}

export const bumps = (x: number, y: number, z: number): number =>
  1.5 + 0.2 * Math.sin(5 * x + 1.3 * y) * Math.cos(4 * y - z) + 0.07 * Math.sin(17 * x + 3 * z);

const box = (sx: number, sy: number, sz: number, at = 0): CorpusMesh => ({
  positions: Float32Array.from({ length: 24 }, (_, i) => {
    const corner = Math.floor(i / 3);
    return at + (corner & (1 << (i % 3)) ? 0.5 : -0.5) * ([sx, sy, sz][i % 3] as number);
  }),
  // biome-ignore format: two triangles a face.
  indices: Uint32Array.of(
    0, 2, 1, 1, 2, 3, 4, 5, 6, 5, 7, 6, 0, 1, 4, 1, 5, 4,
    2, 6, 3, 3, 6, 7, 0, 4, 2, 2, 4, 6, 1, 3, 5, 3, 7, 5,
  ),
});

/** Seeded triangles of no common surface. */
export function soup(count: number, size: number, seed: number = count): CorpusMesh {
  const next = random(seed);
  const unit = () => next() / 2 ** 32;
  const positions = new Float32Array(count * 9);
  for (let t = 0; t < count; t++) {
    const at = [unit() * 4, unit() * 2, unit() * 3];
    for (let k = 0; k < 9; k++) positions[t * 9 + k] = (at[k % 3] as number) + unit() * size;
  }
  return {
    positions,
    indices: Uint32Array.from({ length: count * 3 }, (_, i) => i),
    uvs: Float32Array.from({ length: count * 6 }, () => unit() * 6 - 3),
  };
}

const triangle = (at = 0): CorpusMesh => ({
  positions: Float32Array.of(0, 0, 0, 1, 0.3, 0, 0, 1, 0.2).map((v) => v + at),
  indices: Uint32Array.of(0, 1, 2),
});

const scaled = (m: CorpusMesh, by: number): CorpusMesh => ({
  ...m,
  positions: m.positions.map((v) => v * by),
});

/** Triangles so thin that rounding decides where their normals point. */
function spokes(count: number, seed: number): CorpusMesh {
  const next = random(seed);
  const unit = () => next() / 2 ** 32 - 0.5;
  const positions = Array.from({ length: count }, () => {
    const end = [unit(), unit(), unit()].map((v) => Math.fround(v * 1000));
    return [...end.map(() => unit() * 1e-13), ...end, ...end.map((v) => v / 2)];
  });
  return {
    positions: Float32Array.from(positions.flat()),
    indices: Uint32Array.from({ length: count * 3 }, (_, i) => i),
    resolution: 16,
  };
}

/** `size` by `size` quads around a cylinder, each ring of them turned against the one below. */
function ribbon(size: number): CorpusMesh {
  const at = (i: number, j: number) => j * (size + 1) + i;
  const positions: number[] = [];
  const indices: number[] = [];
  for (let j = 0; j <= size; j++) {
    for (let i = 0; i <= size; i++) {
      const angle = (j / size) * 20 + (i / size) * 3;
      positions.push(Math.cos(angle) * 2, (j / size) * 4, Math.sin(angle) * 2);
      if (i === size || j === size) continue;
      indices.push(at(i, j), at(i + 1, j), at(i, j + 1));
      indices.push(at(i + 1, j), at(i + 1, j + 1), at(i, j + 1));
    }
  }
  return { positions: Float32Array.from(positions), indices: Uint32Array.from(indices) };
}

/** `count` triangles, or about as many, no two of which a box along the axes tells apart well. */
export function hardMeshes(count: number): Record<string, CorpusMesh> {
  const made = (mesh: CorpusMesh) => ({ ...mesh, resolution: 16 });
  const triangles = (corners: (t: number, unit: () => number) => number[]) => {
    const next = random(count);
    const unit = () => next() / 2 ** 32;
    const positions = Array.from({ length: count }, (_, t) => corners(t, unit));
    return made({
      positions: Float32Array.from(positions.flat()),
      indices: Uint32Array.from({ length: count * 3 }, (_, i) => i),
      uvs: Float32Array.from({ length: count * 6 }, unit),
    });
  };
  const rings = Math.round(Math.sqrt(count / 4));
  const ball = sphere(rings, rings * 2, bumps);
  const and = (a: CorpusMesh, b: CorpusMesh) =>
    made({
      positions: Float32Array.of(...a.positions, ...b.positions),
      indices: Uint32Array.of(...a.indices, ...b.indices.map((i) => i + a.positions.length / 3)),
    });
  const corners = [0, 0, 0, 1, 0, 0.1, 1, 1, 0.2, 0, 0, 0, 1, 1, 0.2, 0, 1, 0.1];
  /** Copies of two triangles that make a quad. */
  const quads = (move: (v: number, t: number, i: number, unit: () => number) => number) =>
    triangles((t, unit) =>
      corners.slice((t % 2) * 9, (t % 2) * 9 + 9).map((v, i) => move(v, t >> 1, i, unit)),
    );
  const on = (angle: number, y: number) => [Math.cos(angle), y, Math.sin(angle)];
  return {
    // A millionth of the Mesh: no two of the other triangles are apart in f32 of its size.
    outlier: and(ball, triangle(1e6)),
    "far-ball": made({
      ...ball,
      positions: ball.positions.map((v, i) => v * 20 + (i % 3 ? 0 : 5e6)),
    }),
    "same-quad": quads((v) => v),
    "nearly-the-same-quad": quads((v, _, __, unit) => v + unit() * 1e-6),
    "stacked-quads": quads((v, t, i) => v + (i % 3 === 2 ? t * 1e-6 : 0)),
    fan: triangles((t) => {
      const angle = (2 * Math.PI) / count;
      return [0, 0, 0, ...on(t * angle, -1), ...on((t + 1) * angle, -1)];
    }),
    "twisted-strips": triangles((t) => {
      const strip = t >> 1;
      const [a, b] = [strip, strip + 1].map((n) => (n / (count / 2)) * 2 * Math.PI) as [
        number,
        number,
      ];
      return [...on(a, -5), ...on(b + 2, 5), ...(t % 2 ? on(b, -5) : on(a + 2, 5))];
    }),
    // Its sheared triangles are long and thin, and boxes along the axes of any of them hold few others.
    "twisted-ribbon": made(ribbon(Math.round(Math.sqrt(count / 2)))),
    needles: triangles((_, unit) => {
      const [a, b] = [0, 0].map(() => [unit() * 2, unit() * 2, unit() * 2]) as [number[], number[]];
      return [...a, ...b, ...b.map((v) => v + (unit() - 0.5) * 1e-4)];
    }),
  };
}

/** Meshes of every kind a Mesh SDF is baked from. */
export function meshCorpus(): Record<string, CorpusMesh> {
  const ball = sphere(10, 16);
  const blob = sphere(48, 96, bumps);
  const some = soup(400, 0.8);
  return {
    box: { ...box(1, 1, 1), resolution: 16 },
    "box-of-fine-voxels": { ...box(1, 1, 1), resolution: 64 },
    "box-of-too-many-voxels": { ...box(1, 0.4, 0.2), resolution: 999 },
    "box-of-few-voxels": { ...box(2, 1, 0.5), resolution: 1 },
    "box-of-a-fraction-of-voxels": { ...box(2, 1, 0.5), resolution: 11.5 },
    slab: box(10, 3, 0.2),
    "flat-box": box(10, 3, 0.001),
    "far-box": { ...box(1, 1, 1, 1e5), resolution: 20 },
    "small-box": box(2e-5, 1e-5, 3e-5),
    "no-larger-than-nothing": box(1e-8, 1e-8, 1e-8),
    "huge-box": box(1e6, 3e6, 2e6),
    ball: { ...ball, resolution: 24 },
    "ball-without-uvs": { ...ball, uvs: undefined },
    "ball-of-few-uvs": { ...ball, uvs: ball.uvs.subarray(0, 100) },
    "ball-with-a-hole": { ...ball, indices: ball.indices.subarray(0, -24) },
    "half-a-ball": { ...ball, indices: ball.indices.subarray(0, ball.indices.length / 2) },
    "inside-out-ball": { ...ball, indices: ball.indices.slice().reverse() },
    "ball-of-a-flipped-triangle": {
      ...ball,
      indices: Uint32Array.of(...ball.indices.subarray(3), ...ball.indices.slice(0, 3).reverse()),
    },
    "ball-without-its-last-index": { ...ball, indices: ball.indices.subarray(0, -1) },
    "ball-of-odd-uvs": {
      ...ball,
      uvs: ball.uvs.map(
        (v, i) => [v, Number.NaN, v * 40 - 20, Infinity, -v, 1e9 * v][i % 6] as number,
      ),
    },
    blob,
    "blob-of-fine-voxels": { ...blob, resolution: 40 },
    "large-blob": scaled(blob, 100),
    "double-blob": {
      ...blob,
      indices: Uint32Array.of(...blob.indices, ...blob.indices),
    },
    plane: {
      positions: Float32Array.of(-1, 0, -1, 1, 0, -1, 1, 0, 1, -1, 0, 1),
      indices: Uint32Array.of(0, 2, 1, 0, 3, 2),
      uvs: Float32Array.of(0, 0, 1, 0, 1, 1, 0, 1),
    },
    triangle: triangle(),
    "degenerate-triangles": {
      positions: Float32Array.of(0, 0, 0, 1, 1, 1, 2, 2, 2, 5, 5, 5),
      indices: Uint32Array.of(0, 1, 2, 0, 0, 3),
    },
    "ball-and-degenerate-triangles": {
      ...ball,
      indices: Uint32Array.of(
        0,
        0,
        5,
        ...ball.indices.subarray(0, 300),
        7,
        7,
        7,
        ...ball.indices.subarray(300),
      ),
    },
    soup: some,
    "dense-soup": { ...soup(3000, 0.3), resolution: 32 },
    spokes: spokes(8, 50),
    "repeated-triangle": {
      ...some,
      indices: Uint32Array.from({ length: 900 }, (_, i) => i % 3),
    },
    empty: { ...some, indices: new Uint32Array(0) },
    ...hardMeshes(300),
  };
}

/** The Mesh SDF of a Mesh of one Section. */
export async function bakeMeshSdf(
  positions: Float32Array,
  indices: Uint32Array,
  uvs?: Float32Array,
  options?: MeshSdfBakeOptions,
): Promise<Nullable<BakedMeshSdf>> {
  const [sdf = null] = await bakeMeshSdfs(positions, [indices], uvs, options);
  return sdf;
}

/** `null` for no Mesh SDF. */
export async function sdfDigest(sdf: Nullable<BakedMeshSdf>): Promise<string> {
  if (!sdf) return "null";
  const { voxels, ...rest } = sdf;
  const bytes = new Uint8Array(voxels.buffer, voxels.byteOffset, voxels.byteLength);
  return sha256(new TextEncoder().encode(JSON.stringify(rest)), bytes);
}
