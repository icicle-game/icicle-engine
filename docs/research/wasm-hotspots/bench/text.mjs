// node text.mjs <wasm>: load, shape+layout of unique strings, rasterize glyphs, with the given text WASM.
import { copyFileSync } from "node:fs";

const R = `${process.env.HOME}/.cache/icicle-wasm/wt-ts`;
if (process.argv[2]) copyFileSync(process.argv[2], `${R}/packages/text/wasm/icicle-text.wasm`);
const { loadTextEngine } = await import(`${R}/packages/text/src/index.ts`);
const t0 = performance.now();
const e = await loadTextEngine();
const load = performance.now() - t0;
const style = { family: "ui", size: 13, weight: 400 };
const med = (a) => a.sort((p, q) => p - q)[a.length >> 1];
const shapeT = [];
const rastT = [];
let seed = 1;
const word = () => {
  seed = (seed * 16807) % 2147483647;
  return seed.toString(36);
};
let n = 0;
for (let i = 0; i < 9; i++) {
  const strings = Array.from({ length: 2000 }, () => `Entity ${word()} ${word()} 图层属性 ${word()}`);
  let t = performance.now();
  const glyphs = new Map();
  for (const s of strings) for (const g of e.shape(s, style)) glyphs.set(`${g.instance}:${g.glyph}`, g);
  shapeT.push(performance.now() - t);
  t = performance.now();
  n = 0;
  for (const g of glyphs.values())
    for (let bin = 0; bin < 4; bin++)
      for (const sz of [11, 12, 13, 14, 16, 20]) {
        e.rasterize(g.instance, g.glyph, sz * 64 + i, bin);
        n++;
      }
  rastT.push(performance.now() - t);
}
console.log(
  `${process.argv[2]?.split("/").pop()} load ${load.toFixed(0)} shape 2000 strings ${med(shapeT).toFixed(1)} rasterize ${n} glyphs ${med(rastT).toFixed(1)} ms`,
);
