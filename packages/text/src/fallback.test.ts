import { readFileSync } from "node:fs";
import type { HostFontFile } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { loadTextEngine } from "./index.ts";

const engine = await loadTextEngine();
const ui = { family: "ui", size: 13, lineHeight: 16 };
const read = (file: string) =>
  new Uint8Array(readFileSync(new URL(`../fonts/${file}`, import.meta.url)));
const mono = read("JetBrainsMono.ttf");
const shade = 0x2591; // ░: JetBrains Mono has it, Inter and the Noto Sans SC subset do not
const glyphOf = (cp: number) => engine.layout(String.fromCodePoint(cp), ui).glyphs[0]?.glyph;

/** JetBrains Mono with a format 4 cmap whose segment count runs past the table. */
function malformed(): Uint8Array {
  const bytes = mono.slice();
  const view = new DataView(bytes.buffer);
  for (let i = 0; i < view.getUint16(4); i++) {
    const record = 12 + i * 16;
    if (String.fromCharCode(...bytes.subarray(record, record + 4)) !== "cmap") continue;
    const cmap = view.getUint32(record + 8);
    for (let s = 0; s < view.getUint16(cmap + 2); s++) {
      const at = cmap + view.getUint32(cmap + 8 + s * 8);
      if (view.getUint16(at) === 4) view.setUint16(at + 6, 0xfffe);
    }
  }
  return bytes;
}

test("a code point no Face covers is drawn as .notdef until the Host's fallback font loads", async () => {
  const asked: number[] = [];
  const file: HostFontFile = {
    bytes: mono,
    index: 0,
    name: "JetBrains Mono",
    path: "/sys/mono.ttf",
  };
  engine.useFallback(async (cp) => {
    asked.push(cp);
    return cp === shade ? file : undefined;
  });
  let changed = 0;
  const stop = engine.onFacesChanged(() => changed++);
  const revision = engine.revision;

  expect(glyphOf(shade)).toBe(0);
  expect(engine.missing).toContain(shade);
  glyphOf(shade + 0x1000); // an Extension A hanzi the fallback has nothing for
  await engine.settled();

  expect(asked).toEqual([shade, shade + 0x1000]);
  expect(changed).toBe(1);
  expect(engine.revision).toBe(revision + 1);
  expect(glyphOf(shade)).not.toBe(0);
  expect(engine.shape("░", { family: "mono", size: 13 })[0]?.glyph).not.toBe(0);
  expect(engine.missing).not.toContain(shade);

  // Asked once per code point, even when it is shaped again.
  glyphOf(shade + 0x1000);
  await engine.settled();
  expect(asked).toHaveLength(2);
  stop();
});

test("a fallback font without the code point is not added", async () => {
  const before = (await engine.report()).faces.length;
  engine.useFallback(async () => ({
    bytes: read("Inter.ttf"),
    index: 0,
    name: "Inter",
    path: "/sys/inter.ttf",
  }));
  glyphOf(0x25e2);
  await engine.settled();
  expect((await engine.report()).faces).toHaveLength(before);
  expect(glyphOf(0x25e2)).toBe(0);
});

test("a font whose load traps the module is blocked for the process and the engine keeps working", async () => {
  const before = (await engine.report()).faces.length;
  let bytes = malformed();
  engine.useFallback(async () => ({ bytes, index: 0, name: "Broken", path: "/sys/broken.ttf" }));
  glyphOf(0x23bd);
  await engine.settled();
  expect((await engine.report()).faces).toHaveLength(before);
  expect(glyphOf(0x23bd)).toBe(0);
  expect(engine.layout("A中", ui).glyphs.every((g) => g.glyph !== 0)).toBe(true);

  // The same file is not tried again, even when it now reads fine: Ɓ is in Inter, not in mono.
  bytes = read("Inter.ttf");
  const hook = () => engine.layout("Ɓ", { ...ui, family: "mono" }).glyphs[0]?.glyph;
  expect(hook()).toBe(0);
  await engine.settled();
  expect((await engine.report()).faces).toHaveLength(before);
  expect(hook()).toBe(0);
});

test("the report names the engine, its Faces and where each came from", async () => {
  const report = await engine.report();
  expect(report.engine).toEqual({
    freetype: "2.15.0",
    harfbuzz: "15.1.0",
    wasmSha256: "0d07166a9b0438a02866bcd03061323adc9b2db3081b11d76e4040c15bc077bb",
  });
  expect(report.faces.slice(0, 3)).toEqual([
    {
      family: "Inter",
      name: "Inter.ttf",
      source: "bundled",
      sha256: "29160a80ff49ddcab2c97711247e08b1fab27a484a329ce8b813d820dc559031",
      axes: {
        opsz: { min: 14, default: 14, max: 32 },
        wght: { min: 100, default: 400, max: 900 },
      },
    },
    expect.objectContaining({
      family: "JetBrains Mono",
      name: "JetBrainsMono.ttf",
      source: "bundled",
    }),
    expect.objectContaining({
      family: "Noto Sans SC",
      sha256: "e08d72c850de99066807547678660be49a522663b305a1964cfa30715be663e8",
      axes: { wght: { min: 400, default: 400, max: 600 } },
    }),
  ]);
  expect(report.faces[4]).toEqual({
    family: "JetBrains Mono",
    name: "mono.ttf",
    source: "system",
    path: "/sys/mono.ttf",
    sha256: "48715a42ec242c21e9f02692891e147d022299a52e48d5e413e1a942193ffeda",
    axes: { wght: { min: 100, default: 400, max: 800 } },
  });
  expect(report.instances).toBeGreaterThan(0);
  expect(report.missing).toContain(0x25e2);
});

/** The Noto Sans SC subset with one more Han code point, outside GB2312, mapped to some glyph. */
function notoPlusOne(): { bytes: Uint8Array; rare: number } {
  const bytes = read("NotoSansSC-GB2312.ttf");
  const view = new DataView(bytes.buffer);
  const tables = Array.from({ length: view.getUint16(4) }, (_, i) => 12 + i * 16);
  const record = tables.find((r) => String.fromCharCode(...bytes.subarray(r, r + 4)) === "cmap");
  const cmap = view.getUint32((record as number) + 8);
  const subtables = Array.from({ length: view.getUint16(cmap + 2) }, (_, s) => {
    return cmap + view.getUint32(cmap + 8 + s * 8);
  });
  let rare = 0;
  for (const at of new Set(subtables)) {
    // Format 4: grow the first Han segment that a gap follows by one code point.
    const segments = view.getUint16(at + 6) / 2;
    const end = (s: number) => at + 14 + s * 2;
    const start = (s: number) => at + 16 + segments * 2 + s * 2;
    const rangeOffset = (s: number) => at + 16 + segments * 6 + s * 2;
    for (let s = 0; s < segments - 1; s++) {
      const last = view.getUint16(end(s));
      if (last < 0x4e00 || last + 1 >= view.getUint16(start(s + 1))) continue;
      if (view.getUint16(rangeOffset(s)) !== 0) continue;
      view.setUint16(end(s), last + 1);
      rare = last + 1;
      break;
    }
  }
  return { bytes, rare };
}

test("only the clusters the bundled CJK Face lacks are drawn with the fallback Face", async () => {
  const { bytes, rare } = notoPlusOne();
  const char = String.fromCodePoint(rare);
  const style = { family: "ui", size: 13 };
  engine.useFallback(async (cp) =>
    cp === rare ? { bytes, index: 0, name: "Noto Sans SC", path: "/sys/noto-full.ttf" } : undefined,
  );
  expect(engine.shape(char, style)[0]?.glyph).toBe(0);
  await engine.settled();
  const noto = engine.shape("中", style)[0]?.instance;
  const full = engine.shape(char, style)[0]?.instance;
  expect(full).not.toBe(noto);

  const line = engine.layout(`中文${char}排版。`, { ...ui, lang: "zh-CN" });
  expect(line.glyphs.map((g) => g.instance)).toEqual([noto, noto, full, noto, noto, noto]);
  expect(line.glyphs.every((g) => g.glyph !== 0)).toBe(true);
});

test("a fallback font that traps the shared module after its probe passed is blocked, and the module is made again", async () => {
  const inter = read("Inter.ttf");
  let reads = 0;
  // The probe reads a sound font; the shared module then gets the malformed one.
  engine.useFallback(async () => ({
    get bytes() {
      reads++;
      return reads === 1 ? inter : malformed();
    },
    index: 0,
    name: "Inter",
    path: "/sys/flaky.ttf",
  }));
  const before = (await engine.report()).faces.length;
  const sample = engine.layout("A中░", ui).glyphs;
  const draw = () =>
    sample.map((g) => engine.rasterize(g.instance, g.glyph, 13 * 64, 0).coverage.join());
  const drawn = draw();
  let changed = 0;
  const stop = engine.onFacesChanged(() => changed++);
  const revision = engine.revision;
  const mono = { ...ui, family: "mono" };

  expect(engine.layout("Ƃ", mono).glyphs[0]?.glyph).toBe(0);
  await engine.settled();
  expect(reads).toBe(2);
  expect(changed).toBe(1);
  expect(engine.revision).toBe(revision + 1);
  expect((await engine.report()).faces).toHaveLength(before);
  // Glyphs laid out before keep their Face Instances and draw the same.
  expect(draw()).toEqual(drawn);
  expect(engine.layout("A中░", ui).glyphs).toEqual(sample);

  // The file is not read again for another code point it would cover.
  expect(engine.layout("ƃ", mono).glyphs[0]?.glyph).toBe(0);
  await engine.settled();
  expect(reads).toBe(2);
  stop();
});

test("a project font is probed before it reaches the shared module", () => {
  const revision = engine.revision;
  expect(() => engine.registerFace(malformed(), { family: "broken", hinting: "light" })).toThrow(
    "The font could not be read.",
  );
  // Caught by the probe: the shared module was not made again.
  expect(engine.revision).toBe(revision);
  expect(() => engine.layout("A", { ...ui, family: "broken" })).toThrow(
    'Unknown font family "broken".',
  );
  expect(engine.layout("A中", ui).glyphs.every((g) => g.glyph !== 0)).toBe(true);
});
