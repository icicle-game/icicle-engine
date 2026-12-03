import type { HostFontFile, Optional } from "@icicle-engine/core";
import {
  layoutText,
  type TextLayout,
  type TextLayoutOptions,
  type TextSpan,
  type TextStyle,
} from "./layout.ts";
import { sfntAxes } from "./sfnt.ts";

interface Exports {
  readonly memory: WebAssembly.Memory;
  _initialize(): void;
  itx_alloc(n: number): number;
  itx_free(pointer: number): void;
  itx_version(): number;
  itx_face_load(bytes: number, len: number, index: number, hinting: number): number;
  itx_instance(face: number, wght: number, opsz: number): number;
  itx_shape(
    inst: number,
    utf16: number,
    len: number,
    features: number,
    script: number,
    lang: number,
  ): number;
  itx_shape_buffer(): number;
  itx_glyph_for(inst: number, codePoint: number): number;
  itx_script(codePoint: number): number;
  itx_metrics(inst: number, out: number): void;
  itx_raster(inst: number, glyph: number, size26_6: number, bin: number): number;
}

/** `light` snaps outlines to the pixel grid vertically (the auto-hinter); `none` leaves them. */
export type Hinting = "light" | "none";

/** What a run of text is shaped with; sizes are logical pixels. */
export interface ShapeStyle {
  /** A family id: `ui`, `mono`, `icon`, or one given to `registerFace`. */
  family: string;
  /** Picks the optical size (opsz) of fonts that have one. */
  size: number;
  /** The wght axis coordinate; 400 when absent. */
  weight?: Optional<number>;
  /** OpenType features on top of the family's defaults, as `tnum`, `-calt` or `cv05`. */
  features?: Optional<readonly string[]>;
  /** A BCP 47 language tag; `en` when absent. */
  lang?: Optional<string>;
}

/** One shaped glyph; advances and offsets are in the font units of its instance's `upem`. */
export interface ShapedGlyph {
  /** The Face Instance that draws the glyph. */
  readonly instance: number;
  readonly glyph: number;
  /** The UTF-16 index in the shaped text of the cluster the glyph belongs to. */
  readonly cluster: number;
  readonly xAdvance: number;
  readonly xOffset: number;
  readonly yOffset: number;
}

/** A Face Instance's vertical metrics in font units; the descender is positive below the baseline. */
export interface FontMetrics {
  readonly upem: number;
  readonly ascender: number;
  readonly descender: number;
  readonly lineGap: number;
  readonly xHeight: number;
  readonly capHeight: number;
}

/** An 8-bit coverage bitmap and where it sits relative to the pen position, in device pixels. */
export interface RasterizedGlyph {
  readonly width: number;
  readonly height: number;
  /** From the pen position to the bitmap's left edge. */
  readonly left: number;
  /** From the baseline up to the bitmap's top edge. */
  readonly top: number;
  /** `width * height` bytes, rows from the top. */
  readonly coverage: Uint8Array;
}

/** Where a Face's font came from. */
export type FaceSource = "bundled" | "system" | "project";

/** Variation axes by tag, in user units. */
export type FontAxes = Record<string, { min: number; default: number; max: number }>;

/** A Face as `TextEngine.report` lists it. */
export interface FaceReport {
  /** The font's family name, such as `Inter`. */
  readonly family: string;
  /** The font file's name. */
  readonly name: string;
  readonly source: FaceSource;
  /** Where a system font was read from. */
  readonly path?: Optional<string>;
  /** Of the whole file. */
  readonly sha256: string;
  readonly axes: FontAxes;
}

/** What the Text Engine runs and which fonts it draws with. */
export interface TextEngineReport {
  readonly engine: {
    readonly freetype: string;
    readonly harfbuzz: string;
    readonly wasmSha256: string;
  };
  /** In load order, the Bundled Fonts first. */
  readonly faces: readonly FaceReport[];
  /** Face Instances made so far. */
  readonly instances: number;
  readonly missing: readonly number[];
}

/** A Host's system font lookup, as `Host.fontFallback`. */
export type FontFallback = (codePoint: number) => Promise<Optional<HostFontFile>>;

/** The FreeType + HarfBuzz module and the fonts loaded into it; one per JS realm. */
export interface TextEngine {
  /** `"freetype <version>; harfbuzz <version>"`. */
  readonly version: string;
  /** Code points no Face had a glyph for, most recent last, at most 64. */
  readonly missing: readonly number[];
  /** Grows each time a fallback Face joins the chains, which makes earlier layouts stale. */
  readonly revision: number;
  /**
   * From now on a code point no Face covers, those missing so far included, is looked up once
   * with `fallback`; the font found joins the end of the `ui` and `mono` chains. Undefined stops
   * the lookups.
   */
  useFallback(fallback: Optional<FontFallback>): void;
  /** Calls `listener` after a fallback Face joined the chains; returns what stops it. */
  onFacesChanged(listener: () => void): () => void;
  /** Settles once every fallback lookup asked for so far has loaded its font or given up. */
  settled(): Promise<void>;
  report(): Promise<TextEngineReport>;
  /**
   * Loads a font and appends it to the family's fallback chain, creating the family when it is
   * new. Returns the Face id; throws when the font does not open and draw in a module of its own.
   */
  registerFace(bytes: Uint8Array, options: { family: string; hinting: Hinting }): number;
  /**
   * Shapes the text: splits it by Unicode Script, gives each grapheme cluster the first Face in
   * the family's chain that covers it and returns the glyphs in visual order.
   */
  shape(text: string, style: ShapeStyle): readonly ShapedGlyph[];
  metrics(instance: number): FontMetrics;
  /** The Face Instance of the family's primary Face at the style, which places the baseline. */
  primary(style: ShapeStyle): number;
  /** The instance's glyph for a code point, without shaping; 0 when its Face has none. */
  glyphFor(instance: number, codePoint: number): number;
  /** Shapes, wraps and truncates text; the last 2048 layouts are cached. */
  layout(
    content: string | readonly TextSpan[],
    style: TextStyle,
    options?: TextLayoutOptions,
  ): TextLayout;
  /**
   * The glyph at `size26_6` device pixels (26.6 fixed point), its outline shifted right by
   * `bin / 4` px.
   */
  rasterize(instance: number, glyph: number, size26_6: number, bin: number): RasterizedGlyph;
}

const tag = (s: string): number =>
  ((s.charCodeAt(0) << 24) | (s.charCodeAt(1) << 16) | (s.charCodeAt(2) << 8) | s.charCodeAt(3)) >>>
  0;
const common = tag("Zyyy");
const inherited = tag("Zinh");
const unknown = tag("Zzzz");
const weak = (script: number): boolean =>
  script === common || script === inherited || script === unknown;

/** Punctuation that takes the CJK Face whatever surrounds it when `lang` is Chinese. */
const zhPunctuation = new Set([..."“”‘’…—·"].map((c) => c.codePointAt(0)));
const cjkProbe = 0x4e2d; // 中
const graphemes = new Intl.Segmenter();

const shapeCacheSize = 4096;
const layoutCacheSize = 2048;
const missingLimit = 64;

interface Family {
  faces: number[];
  /** Default features applied to digit runs only (Inter's tnum also widens hyphens). */
  digitFeatures: readonly string[];
  /** Whether system fallback Faces join the chain. */
  fallback: boolean;
}

interface FaceRecord {
  readonly about: Omit<FaceReport, "sha256">;
  /** Where the font's bytes sit in the module's memory. */
  at: number;
  readonly length: number;
  readonly index: number;
  readonly hinting: Hinting;
  /** The Face trapped the module: it stays loaded, so ids stay put, but no chain holds it. */
  blocked: boolean;
  sha256?: Promise<string>;
}

async function sha256(bytes: Uint8Array<ArrayBuffer>): Promise<string> {
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
  return [...digest].map((b) => b.toString(16).padStart(2, "0")).join("");
}

/** Runs of digits with single `.`, `,` or `:` between two digits. */
const digitRun = /[0-9](?:[.,:]?[0-9])*/g;

/** The family's digit features as HarfBuzz ranges over `text`, then the style's own features. */
function featureList(family: Family, text: string, own: readonly string[]): string {
  const ranged = [...text.matchAll(digitRun)].flatMap((m) =>
    family.digitFeatures.map((f) => `${f}[${m.index}:${m.index + m[0].length}]`),
  );
  return [...ranged, ...own].join(",");
}

async function readBytes(url: URL): Promise<Uint8Array<ArrayBuffer>> {
  if (url.protocol === "file:") {
    const embedded = (
      globalThis as { Bun?: { embeddedFiles?: readonly (Blob & { name?: string })[] } }
    ).Bun?.embeddedFiles;
    const base = url.pathname.split("/").pop();
    const hit = base && embedded ? embedded.find((f) => f.name === base) : undefined;
    if (hit) return new Uint8Array(await hit.arrayBuffer());
    // biome-ignore lint/correctness/noNodejsModules: only a file: URL gets here, which means Node.
    const { readFile } = await import("node:fs/promises");
    return (await readFile(url)) as Uint8Array<ArrayBuffer>;
  }
  const response = await fetch(url);
  if (!response.ok) throw new Error(`Failed to load ${url.href}: HTTP ${response.status}.`);
  return new Uint8Array(await response.arrayBuffer());
}

// The module imports a few WASI functions it never needs: no environment, every call fails.
function wasiStubs(module: WebAssembly.Module, memory: () => WebAssembly.Memory) {
  const stubs: Record<string, (...args: number[]) => number> = {};
  for (const { module: from, name } of WebAssembly.Module.imports(module)) {
    if (from !== "wasi_snapshot_preview1") continue;
    stubs[name] = () => 52; // ENOSYS
  }
  stubs.environ_sizes_get = (count = 0, size = 0) => {
    new DataView(memory().buffer).setUint32(count, 0, true);
    new DataView(memory().buffer).setUint32(size, 0, true);
    return 0;
  };
  stubs.proc_exit = (code = 0) => {
    throw new Error(`The Text Engine module exited with code ${code}.`);
  };
  return { wasi_snapshot_preview1: stubs };
}

function instantiate(module: WebAssembly.Module): Exports {
  let exports: Optional<Exports>;
  const memory = (): WebAssembly.Memory => (exports as Exports).memory;
  const instance = new WebAssembly.Instance(module, wasiStubs(module, memory));
  exports = instance.exports as unknown as Exports;
  exports._initialize();
  return exports;
}

/** Copies the font into the module's memory, where it stays for the Face, and opens it. */
function openFace(
  x: Exports,
  bytes: Uint8Array,
  index: number,
  hinting: Hinting,
): { face: number; at: number } {
  const at = x.itx_alloc(bytes.length);
  new Uint8Array(x.memory.buffer, at, bytes.length).set(bytes);
  const face = x.itx_face_load(at, bytes.length, index, hinting === "light" ? 1 : 0);
  if (face < 0) x.itx_free(at);
  return { face, at };
}

/**
 * Whether the font opens and draws the code point (`.notdef` without one), tried in a module of
 * its own: FreeType traps the module on some malformed fonts instead of failing their load.
 */
function probe(
  module: WebAssembly.Module,
  bytes: Uint8Array,
  index: number,
  hinting: Hinting,
  codePoint?: number,
): "ok" | "uncovered" | "broken" {
  try {
    const x = instantiate(module);
    const { face } = openFace(x, bytes, index, hinting);
    if (face < 0) return "broken";
    const inst = x.itx_instance(face, 400, 14);
    const glyph = codePoint === undefined ? 0 : x.itx_glyph_for(inst, codePoint);
    if (codePoint !== undefined && glyph === 0) return "uncovered";
    x.itx_raster(inst, glyph, 16 * 64, 0);
    return "ok";
  } catch {
    return "broken";
  }
}

const bundled = [
  { name: "Inter.ttf", family: "Inter", hinting: "light" },
  { name: "JetBrainsMono.ttf", family: "JetBrains Mono", hinting: "light" },
  { name: "NotoSansSC-GB2312.ttf", family: "Noto Sans SC", hinting: "light" },
  { name: "icicle-icons.ttf", family: "Icicle Icons", hinting: "none" },
] as const;

async function load(): Promise<TextEngine> {
  const [wasm, ...fonts] = await Promise.all([
    readBytes(new URL("../wasm/icicle-text.wasm", import.meta.url)),
    ...bundled.map((b) => readBytes(new URL(`../fonts/${b.name}`, import.meta.url))),
  ]);
  const wasmSha256 = sha256(wasm);
  // Without crypto.subtle (a page outside a secure context) only `report` fails.
  wasmSha256.catch(() => undefined);
  const module = await WebAssembly.compile(wasm);
  let x = instantiate(module);
  const memory = (): WebAssembly.Memory => x.memory;

  const encoder = new TextEncoder();
  const cString = (s: string): number => {
    const bytes = encoder.encode(s);
    const at = x.itx_alloc(bytes.length + 1);
    new Uint8Array(memory().buffer, at, bytes.length + 1).set([...bytes, 0]);
    return at;
  };
  const readCString = (pointer: number): string => {
    const bytes = new Uint8Array(memory().buffer, pointer);
    return new TextDecoder().decode(bytes.subarray(0, bytes.indexOf(0)));
  };

  const families = new Map<string, Family>();
  const missing: number[] = [];
  const shapeCache = new Map<string, readonly ShapedGlyph[]>();
  const layoutCache = new Map<string, TextLayout>();
  const listeners = new Set<() => void>();
  let revision = 0;

  const faces: FaceRecord[] = [];
  /** Each Face Instance's arguments, by id. */
  const made: { face: number; wght: number; opsz: number }[] = [];
  /** The Face of the module call in progress, which a trap is blamed on. */
  let culprit: Optional<number>;

  /** Drops every layout, as after the Faces changed, and tells the listeners. */
  const facesChanged = (): void => {
    shapeCache.clear();
    layoutCache.clear();
    revision++;
    for (const listener of listeners) listener();
  };
  /** Replaces a trapped module with a new one that has the same Faces and Face Instances ids. */
  const rebuild = (): void => {
    const old = x.memory.buffer;
    x = instantiate(module);
    for (const face of faces) {
      const bytes = new Uint8Array(old, face.at, face.length);
      face.at = openFace(x, bytes, face.index, face.hinting).at;
    }
    for (const m of made) x.itx_instance(m.face, m.wght, m.opsz);
    facesChanged();
  };

  const loadFace = (
    bytes: Uint8Array,
    hinting: Hinting,
    about: Omit<FaceReport, "sha256" | "axes">,
    index = 0,
  ): number => {
    let opened = { face: -1, at: 0 };
    try {
      opened = openFace(x, bytes, index, hinting);
    } catch (error) {
      if (!(error instanceof WebAssembly.RuntimeError)) throw error;
      rebuild();
    }
    if (opened.face < 0) throw new Error("The font could not be read.");
    const axes = sfntAxes(bytes, index);
    const { at } = opened;
    faces.push({
      about: { ...about, axes },
      at,
      length: bytes.length,
      index,
      hinting,
      blocked: false,
    });
    return opened.face;
  };
  const [interFace, monoFace, cjkFace, iconFace] = bundled.map((b, i) =>
    loadFace(fonts[i] as Uint8Array, b.hinting, {
      name: b.name,
      family: b.family,
      source: "bundled",
    }),
  ) as [number, number, number, number];
  families.set("ui", { faces: [interFace, cjkFace], digitFeatures: ["tnum"], fallback: true });
  families.set("mono", { faces: [monoFace, cjkFace], digitFeatures: [], fallback: true });
  // Icons are looked up by code point, never shaped, and unhinted so round shapes stay symmetric.
  families.set("icon", { faces: [iconFace], digitFeatures: [], fallback: false });

  const shapeRun = (
    inst: number,
    text: string,
    offset: number,
    features: string,
    script: number,
    lang: string,
  ): readonly ShapedGlyph[] => {
    const key = `${inst}\u0000${features}\u0000${script}\u0000${lang}\u0000${text}`;
    const hit = shapeCache.get(key);
    if (hit) {
      shapeCache.delete(key);
      shapeCache.set(key, hit);
      return offset === 0 ? hit : hit.map((g) => ({ ...g, cluster: g.cluster + offset }));
    }
    culprit = made[inst]?.face;
    const utf16 = x.itx_alloc(text.length * 2);
    const units = new Uint16Array(memory().buffer, utf16, text.length);
    for (let i = 0; i < text.length; i++) units[i] = text.charCodeAt(i);
    const featuresAt = cString(features);
    const langAt = cString(lang);
    const count = x.itx_shape(inst, utf16, text.length, featuresAt, script, langAt);
    x.itx_free(utf16);
    x.itx_free(featuresAt);
    x.itx_free(langAt);
    const out = new Int32Array(memory().buffer, x.itx_shape_buffer(), Math.max(count, 0) * 5);
    const glyphs: ShapedGlyph[] = [];
    for (let g = 0; g < count; g++) {
      glyphs.push({
        instance: inst,
        glyph: out[g * 5] as number,
        cluster: out[g * 5 + 1] as number,
        xAdvance: out[g * 5 + 2] as number,
        xOffset: out[g * 5 + 3] as number,
        yOffset: out[g * 5 + 4] as number,
      });
    }
    shapeCache.set(key, glyphs);
    if (shapeCache.size > shapeCacheSize) shapeCache.delete(shapeCache.keys().next().value ?? "");
    return offset === 0 ? glyphs : glyphs.map((g) => ({ ...g, cluster: g.cluster + offset }));
  };

  const familyOf = (style: ShapeStyle): Family => {
    const family = families.get(style.family);
    if (!family) throw new Error(`Unknown font family "${style.family}".`);
    return family;
  };
  const instanceOf = (face: number, style: ShapeStyle): number => {
    culprit = face;
    const [wght, opsz] = [style.weight ?? 400, Math.round(style.size)];
    const inst = x.itx_instance(face, wght, opsz);
    if (inst >= 0) made[inst] ??= { face, wght, opsz };
    return inst;
  };
  const glyphOf = (inst: number, cp: number): number => {
    culprit = made[inst]?.face;
    return x.itx_glyph_for(inst, cp);
  };
  const coveredBy = (face: number, cp: number): boolean =>
    glyphOf(instanceOf(face, { family: "", size: 14 }), cp) !== 0;
  const isBlocked = (inst: number): boolean => faces[made[inst]?.face ?? -1]?.blocked === true;

  // System fallback: one lookup per code point, one at a time, so a lookup sees the fonts the
  // lookups before it found.
  let fallback: Optional<FontFallback>;
  let queue: Promise<void> = Promise.resolve();
  const asked = new Set<number>();
  const systemFaces: number[] = [];
  /** Files by `path#index`: those loaded, and those that would not open or trapped the module. */
  const loaded = new Set<string>();
  const broken = new Set<string>();

  /**
   * After the module trapped: blocks the Face it was using unless that is a Bundled Font, then
   * makes the module again. False when the error is not a trap or no Face could be blocked.
   */
  const heal = (error: unknown): boolean => {
    if (!(error instanceof WebAssembly.RuntimeError)) return false;
    const blame = culprit === undefined ? undefined : faces[culprit];
    const blocking = blame !== undefined && blame.about.source !== "bundled" && !blame.blocked;
    if (blocking) {
      blame.blocked = true;
      if (blame.about.path !== undefined) broken.add(`${blame.about.path}#${blame.index}`);
      for (const [name, family] of families) {
        family.faces = family.faces.filter((f) => f !== culprit);
        if (family.faces.length === 0) families.delete(name);
      }
    }
    rebuild();
    return blocking;
  };
  /** Runs `run` again after each trap a Face was blocked for. */
  const guarded =
    <A extends unknown[], R>(run: (...args: A) => R) =>
    (...args: A): R => {
      for (;;) {
        culprit = undefined;
        try {
          return run(...args);
        } catch (error) {
          if (!heal(error)) throw error;
        }
      }
    };
  const coveredBySystem = guarded((cp: number) =>
    systemFaces.some((f) => !faces[f]?.blocked && coveredBy(f, cp)),
  );

  const fallBack = async (from: FontFallback, cp: number): Promise<void> => {
    if (coveredBySystem(cp)) return;
    const file = await from(cp);
    if (!file) return;
    const key = `${file.path}#${file.index}`;
    if (loaded.has(key) || broken.has(key)) return;
    const verdict = probe(module, file.bytes, file.index, "light", cp);
    if (verdict === "broken") broken.add(key);
    if (verdict !== "ok") return;
    const name = file.path.split(/[\\/]/).at(-1) ?? file.path;
    const about = { family: file.name, name, source: "system", path: file.path } as const;
    let face: number;
    try {
      face = loadFace(file.bytes, "light", about, file.index);
    } catch {
      broken.add(key);
      return;
    }
    loaded.add(key);
    systemFaces.push(face);
    for (const family of families.values()) if (family.fallback) family.faces.push(face);
    try {
      for (let i = missing.length - 1; i >= 0; i--) {
        if (coveredBy(face, missing[i] as number)) missing.splice(i, 1);
      }
    } catch (error) {
      if (!heal(error)) throw error;
      return;
    }
    // Shaped runs are keyed by Face Instance, so only layouts still hold the .notdef glyphs.
    facesChanged();
  };
  const ask = (cp: number): void => {
    const from = fallback;
    if (!from || asked.has(cp)) return;
    asked.add(cp);
    queue = queue.then(() => fallBack(from, cp)).catch(() => undefined);
  };

  const shape = (text: string, style: ShapeStyle): readonly ShapedGlyph[] => {
    const family = familyOf(style);
    const chain = family.faces.map((f) => instanceOf(f, style));
    const primary = chain[0] as number;
    const lang = style.lang ?? "en";
    const ownFeatures = style.features ?? [];
    const covers = (inst: number, cp: number): boolean => glyphOf(inst, cp) !== 0;
    const cjk = lang.toLowerCase().startsWith("zh")
      ? chain.find((inst) => covers(inst, cjkProbe))
      : undefined;

    // Code points with their UTF-16 index and script; weak ones join the run before them.
    const points: { cp: number; at: number; own: number; script: number; strong: boolean }[] = [];
    for (let at = 0; at < text.length; ) {
      const cp = text.codePointAt(at) as number;
      const script = x.itx_script(cp);
      points.push({ cp, at, own: script, script, strong: !weak(script) });
      at += cp > 0xffff ? 2 : 1;
    }
    let current = points.find((p) => p.strong)?.script ?? 0;
    for (const p of points) {
      if (p.strong) current = p.script;
      p.script = current;
    }

    const clusterStarts = new Set(Array.from(graphemes.segment(text), (s) => s.index));
    const glyphs: ShapedGlyph[] = [];
    for (let start = 0; start < points.length; ) {
      let end = start;
      while (end < points.length && points[end]?.script === points[start]?.script) end++;
      const segment = points.slice(start, end);
      const strong = segment.some((p) => p.strong) ? segment.filter((p) => p.strong) : segment;
      // Weak clusters take the run's Face; a strong cluster takes the first Face that covers it.
      const chosen = chain.find((inst) => strong.some((p) => covers(inst, p.cp))) ?? primary;
      const candidates = [chosen, ...chain];
      const faceOf: number[] = [];
      for (let c = 0; c < segment.length; ) {
        let next = c + 1;
        while (next < segment.length && !clusterStarts.has(segment[next]?.at as number)) next++;
        const cluster = segment.slice(c, next);
        const own = cluster.filter((p) => p.own !== inherited);
        const need = own.length > 0 ? own : cluster;
        const first = need[0] as (typeof points)[number];
        let inst: Optional<number>;
        if (cjk !== undefined && zhPunctuation.has(first.cp) && covers(cjk, first.cp)) inst = cjk;
        else inst = candidates.find((f) => need.every((p) => covers(f, p.cp)));
        inst ??= candidates.find((f) => covers(f, first.cp)) ?? primary;
        for (const p of need) {
          if (chain.some((f) => covers(f, p.cp))) continue;
          if (missing.includes(p.cp)) missing.splice(missing.indexOf(p.cp), 1);
          missing.push(p.cp);
          if (missing.length > missingLimit) missing.shift();
          ask(p.cp);
        }
        for (let i = c; i < next; i++) faceOf.push(inst);
        c = next;
      }
      const script = weak(segment[0]?.script ?? 0) ? 0 : (segment[0]?.script ?? 0);
      for (let r = 0; r < segment.length; ) {
        let s = r;
        while (s < segment.length && faceOf[s] === faceOf[r]) s++;
        const from = segment[r]?.at as number;
        const run = text.slice(from, points[start + s]?.at ?? text.length);
        glyphs.push(
          ...shapeRun(
            faceOf[r] as number,
            run,
            from,
            featureList(family, run, ownFeatures),
            script,
            lang,
          ),
        );
        r = s;
      }
      start = end;
    }
    return glyphs;
  };

  const metricsCache = new Map<number, FontMetrics>();
  const metrics = (inst: number): FontMetrics => {
    const hit = metricsCache.get(inst);
    if (hit) return hit;
    culprit = made[inst]?.face;
    const out = x.itx_alloc(24);
    x.itx_metrics(inst, out);
    const [upem, ascender, descender, lineGap, xHeight, capHeight] = new Int32Array(
      memory().buffer,
      out,
      6,
    );
    x.itx_free(out);
    const m: FontMetrics = {
      upem: upem as number,
      ascender: ascender as number,
      descender: 0 - (descender as number),
      lineGap: lineGap as number,
      xHeight: xHeight as number,
      capHeight: capHeight as number,
    };
    metricsCache.set(inst, m);
    return m;
  };
  const primary = (style: ShapeStyle): number =>
    instanceOf(familyOf(style).faces[0] as number, style);
  const version = readCString(x.itx_version());

  return {
    version,
    missing,
    get revision() {
      return revision;
    },
    useFallback(next) {
      fallback = next;
      for (const cp of [...missing]) ask(cp);
    },
    onFacesChanged(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    settled: () => queue,
    async report() {
      const [, freetype = "", harfbuzz = ""] = /freetype (\S+); harfbuzz (\S+)/.exec(version) ?? [];
      const listed = await Promise.all(
        faces
          .filter((face) => !face.blocked)
          .map(async (face) => {
            face.sha256 ??= sha256(new Uint8Array(memory().buffer, face.at, face.length));
            return { ...face.about, sha256: await face.sha256 };
          }),
      );
      return {
        engine: { freetype, harfbuzz, wasmSha256: await wasmSha256 },
        faces: listed,
        instances: made.length,
        missing: [...missing],
      };
    },
    registerFace(bytes, { family, hinting }) {
      if (probe(module, bytes, 0, hinting) !== "ok") throw new Error("The font could not be read.");
      const face = loadFace(bytes, hinting, { family, name: family, source: "project" });
      const existing = families.get(family);
      if (existing) existing.faces.push(face);
      else families.set(family, { faces: [face], digitFeatures: [], fallback: false });
      return face;
    },
    shape: guarded(shape),
    metrics: guarded(metrics),
    primary: guarded(primary),
    glyphFor: guarded((inst, codePoint) => (isBlocked(inst) ? 0 : glyphOf(inst, codePoint))),
    layout: guarded((content, style, options = {}) => {
      const key = JSON.stringify([content, style, options]);
      const hit = layoutCache.get(key);
      if (hit) {
        layoutCache.delete(key);
        layoutCache.set(key, hit);
        return hit;
      }
      const laid = layoutText({ shape, metrics, primary }, content, style, options);
      layoutCache.set(key, laid);
      if (layoutCache.size > layoutCacheSize) {
        layoutCache.delete(layoutCache.keys().next().value ?? "");
      }
      return laid;
    }),
    rasterize: guarded((inst: number, glyph: number, size26_6: number, bin: number) => {
      // A layout from before its Face was blocked; the next layout no longer has it.
      if (isBlocked(inst))
        return { width: 0, height: 0, left: 0, top: 0, coverage: new Uint8Array() };
      culprit = made[inst]?.face;
      const at = x.itx_raster(inst, glyph, size26_6, bin);
      if (at === 0) throw new Error(`Glyph ${glyph} of instance ${inst} could not be rendered.`);
      const [width, height, left, top] = new Int32Array(memory().buffer, at, 4) as unknown as [
        number,
        number,
        number,
        number,
      ];
      const coverage = new Uint8Array(memory().buffer, at + 16, width * height).slice();
      return { width, height, left, top, coverage };
    }),
  };
}

let engine: Optional<Promise<TextEngine>>;

/** The realm's Text Engine, loaded on the first call; later calls return the same promise. */
export function loadTextEngine(): Promise<TextEngine> {
  engine ??= load();
  return engine;
}
