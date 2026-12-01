/**
 * Generates the swarm's PNG textures, all drawn from formulas:
 * - `textures/creatures.png`: four species, one per row, each in four frames of a swimming stroke,
 *   seen from above with the head along +x, gray so that each Sprite tints its own.
 * - `textures/water.png`: the lit water behind them.
 * - `textures/reef.png`: a row of reef fronds that stands in front of them.
 * - `textures/lure.png`: a soft glow.
 *
 * Run from anywhere: `node examples/swarm/scripts/generate-assets.ts`.
 */
import { mkdir, writeFile } from "node:fs/promises";
import { encode } from "fast-png";

const textures = new URL("../assets/textures/", import.meta.url);

type Rgba = readonly [number, number, number, number];
/** The color at a pixel's fraction of the picture, from its top left corner. */
type Paint = (u: number, v: number) => Rgba;

const clamp01 = (v: number): number => Math.max(0, Math.min(1, v));
const byte = (v: number): number => Math.round(clamp01(v) * 255);
const mix = (a: number, b: number, t: number): number => a + (b - a) * t;
const step = (from: number, to: number, v: number): number => {
  const t = clamp01((v - from) / (to - from));
  return t * t * (3 - 2 * t);
};
const bump = (v: number, at: number, width: number): number => Math.exp(-(((v - at) / width) ** 2));

/** A PNG of `paint`, averaged over `samples`² points of each pixel, weighted by their alpha. */
function png(width: number, height: number, samples: number, paint: Paint): Uint8Array {
  const data = new Uint8Array(width * height * 4);
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      let [red, green, blue, alpha] = [0, 0, 0, 0];
      for (let k = 0; k < samples * samples; k++) {
        const u = (x + ((k % samples) + 0.5) / samples) / width;
        const v = (y + (Math.floor(k / samples) + 0.5) / samples) / height;
        const [r, g, b, a] = paint(u, v);
        red += r * a;
        green += g * a;
        blue += b * a;
        alpha += a;
      }
      const solid = alpha || 1;
      data.set(
        [red / solid, green / solid, blue / solid, alpha / samples ** 2].map(byte),
        (y * width + x) * 4,
      );
    }
  }
  return encode({ width, height, data, channels: 4 });
}

interface Species {
  /** Half the body's width, `t` from 0 at the nose to 1 at the end of the tail. */
  readonly body: (t: number) => number;
  /** How far the fins reach sideways at `t`. */
  readonly fins: (t: number) => number;
  /** How far the tail swings. */
  readonly swing: number;
}

const species: readonly Species[] = [
  // A slender dart with a forked tail.
  {
    body: (t) => 0.2 * Math.sqrt(clamp01(t * 5)) * (1 - 0.93 * step(0.15, 0.78, t)),
    fins: (t) => 0.34 * step(0.74, 0.96, t) + 0.3 * step(0.24, 0.42, t) * (1 - step(0.42, 0.46, t)),
    swing: 0.2,
  },
  // A glider: wide swept wings and a whip of a tail.
  {
    body: (t) => 0.17 * Math.sqrt(clamp01(t * 4)) * (1 - 0.96 * step(0.2, 0.7, t)),
    fins: (t) => 0.8 * step(0.06, 0.48, t) * (1 - step(0.46, 0.6, t)),
    swing: 0.13,
  },
  // A round drifter with a small paddle.
  {
    body: (t) => 0.36 * Math.sqrt(clamp01(t * 4)) * (1 - 0.86 * step(0.22, 0.62, t)),
    fins: (t) => 0.3 * step(0.72, 0.86, t) * (1 - step(0.88, 0.98, t)),
    swing: 0.24,
  },
  // A needle with a long ribbon of fin.
  {
    body: (t) => 0.1 * Math.sqrt(clamp01(t * 6)) * (1 - 0.8 * step(0.3, 1, t)),
    fins: (t) => 0.24 * step(0.28, 0.5, t) * (1 - step(0.6, 0.98, t)),
    swing: 0.3,
  },
];

const FRAMES = 4;

const creatures: Paint = (u, v) => {
  const kind = species[Math.floor(v * species.length)] as Species;
  const stroke = (Math.floor(u * FRAMES) / FRAMES) * Math.PI * 2;
  // The cell from -1 to 1, with an empty margin so that small mips do not bleed into each other.
  const x = (((u * FRAMES) % 1) * 2 - 1) * 1.12;
  const y = (((v * species.length) % 1) * 2 - 1) * 1.12;
  const t = (0.92 - x) / 1.84;
  if (t < 0 || t > 1) return [1, 1, 1, 0];
  const bent = y - kind.swing * t * t * Math.sin(stroke - t * 4.2);
  const across = Math.abs(bent);
  const width = kind.body(t);
  const reach = width + kind.fins(t) * (0.86 + 0.14 * Math.sin(stroke));
  // The fins are thinner than the body, and ribbed.
  const fin = (1 - step(reach * 0.72, reach, across)) * (0.5 + 0.12 * Math.cos(across * 46));
  const body = 1 - step(width * 0.78, width, across);
  const spine = bump(across, 0, 0.035 + width * 0.3) * (1 - step(0.5, 1, t));
  const eye = bump(t, 0.16, 0.035) * bump(across, width * 0.62, 0.045);
  const shade = mix(0.55, 0.8, body) + 0.35 * spine - 0.75 * eye * body;
  return [shade, shade, shade, Math.max(fin, body)];
};

/** The rays of light that fall slanted from the surface at the top. */
const rays: readonly (readonly [at: number, width: number, strength: number])[] = [
  [0.12, 0.05, 0.5],
  [0.3, 0.09, 0.8],
  [0.43, 0.035, 0.55],
  [0.58, 0.07, 1],
  [0.74, 0.045, 0.6],
  [0.9, 0.08, 0.7],
];

const water: Paint = (u, v) => {
  const lit = (1 - v) ** 1.9;
  const glow = bump(u, 0.52, 0.5) * lit;
  let ray = 0;
  for (const [at, width, strength] of rays) {
    ray += strength * bump(u - (v - 0.2) * (at - 0.5) * 0.55, at, width * (0.6 + v));
  }
  ray *= lit * 0.22;
  return [
    0.012 + 0.03 * lit + 0.07 * glow + 0.1 * ray,
    0.075 + 0.13 * lit + 0.3 * glow + 0.42 * ray,
    0.14 + 0.17 * lit + 0.28 * glow + 0.4 * ray,
    1,
  ];
};

/** Fronds of the reef: where each grows, how tall, how wide, how far it leans. */
const FRONDS = 46;
const fronds = Array.from({ length: FRONDS }, (_, i) => {
  const r = (salt: number) => {
    const s = Math.sin(i * 127.1 + salt * 311.7) * 43758.5453;
    return s - Math.floor(s);
  };
  const at = (i + r(1)) / FRONDS;
  // Tall toward the sides, low in the middle where the school turns.
  const side = Math.abs(at - 0.5) * 2;
  return {
    at,
    tall: (0.2 + 0.3 * r(2)) * (0.45 + 1.1 * side ** 2.4),
    wide: 0.006 + 0.008 * r(3),
    lean: (r(4) - 0.5) * 0.1,
    wave: r(5) * 6.28,
  };
});

const reef: Paint = (u, v) => {
  const up = 1 - v;
  const ground = 0.05 + 0.03 * Math.sin(u * 17) + 0.02 * Math.sin(u * 41 + 1);
  let a = step(ground + 0.015, ground - 0.015, up);
  for (const { at, tall, wide, lean, wave } of fronds) {
    const h = up / tall;
    if (h > 1) continue;
    const x = at + lean * h * h + 0.008 * Math.sin(h * 6 + wave);
    const edge = wide * (1 - h) ** 0.6 * (0.8 + 0.2 * Math.sin(h * 30 + wave));
    a = Math.max(a, step(edge, edge * 0.55, Math.abs(u - x)));
  }
  const rise = clamp01(up * 2.4);
  return [0.004 + 0.006 * rise, 0.02 + 0.03 * rise, 0.04 + 0.04 * rise, a];
};

const lure: Paint = (u, v) => {
  const r = Math.hypot(u - 0.5, v - 0.5) * 2;
  return [1, 1, 1, clamp01(Math.exp(-r * r * 26) + 0.3 * (1 - clamp01(r)) ** 2.4)];
};

await mkdir(textures, { recursive: true });
await writeFile(new URL("creatures.png", textures), png(256, 256, 4, creatures));
await writeFile(new URL("water.png", textures), png(256, 144, 1, water));
await writeFile(new URL("reef.png", textures), png(1024, 256, 2, reef));
await writeFile(new URL("lure.png", textures), png(64, 64, 2, lure));
