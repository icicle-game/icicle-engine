import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { Material } from "../materials/material.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { uploadWords } from "../storage-words.ts";

type Rgb = readonly [number, number, number];
type Vec2 = readonly [number, number];

/** Shading-model-agnostic surface summary consumed by `gi.global_sdf`. */
export interface GiSurfaceMaterial {
  readonly baseColor: Rgb;
  readonly roughness: number;
  readonly emissive: Rgb;
  readonly flags: number;
  readonly baseColorTexture: number;
  readonly emissiveTexture: number;
  readonly uvScale: Vec2;
  readonly uvOffset: Vec2;
}

const recordWords = 12;

const f32Scratch = new Float32Array(1);
const u32Scratch = new Uint32Array(f32Scratch.buffer);

/** Converts a finite f32 to IEEE 754 binary16 bits (matching WGSL `unpack2x16float`). */
function float32ToFloat16(value: number): number {
  f32Scratch[0] = value;
  const bits = u32Scratch[0] as number;
  const sign = (bits >>> 16) & 0x8000;
  const exp = ((bits >>> 23) & 0xff) - 127 + 15;
  let mant = bits & 0x7fffff;
  if (exp <= 0) {
    if (exp < -10) return sign;
    mant = (mant | 0x800000) >>> (1 - exp);
    return sign | ((mant + 0x1000) >>> 13);
  }
  if (exp >= 31) return sign | 0x7c00;
  return sign | (exp << 10) | ((mant + 0x1000) >>> 13);
}

function pack2x16f(x: number, y: number): number {
  return (float32ToFloat16(x) | (float32ToFloat16(y) << 16)) >>> 0;
}

function rgbOf(value: unknown, fallback: Rgb): Rgb {
  if (Array.isArray(value) && value.length >= 3) {
    return [Number(value[0]) || 0, Number(value[1]) || 0, Number(value[2]) || 0];
  }
  return fallback;
}

function vec2Of(value: unknown, fallback: Vec2): Vec2 {
  if (Array.isArray(value) && value.length >= 2) {
    return [Number(value[0]) || 0, Number(value[1]) || 0];
  }
  return fallback;
}

function texHandle(value: unknown, textures: { handleOf(ref: string): number }): number {
  return typeof value === "string" && value.length > 0 ? textures.handleOf(value) : 0;
}

/** Extracts a compact shading-model-independent GI material record from any Material. */
export function extractGiMaterial(
  material: Material,
  textures: { handleOf(ref: string): number },
  custom?: Optional<(params: Readonly<Record<string, unknown>>) => Partial<GiSurfaceMaterial>>,
): GiSurfaceMaterial {
  const p = material.params;
  const uvScale = vec2Of(p.uvScale, [1, 1]);
  const uvOffset = vec2Of(p.uvOffset, [0, 0]);

  if (custom) {
    const override = custom(p);
    return {
      baseColor: override.baseColor ?? [0.5, 0.5, 0.5],
      roughness: override.roughness ?? 0.8,
      emissive: override.emissive ?? [0, 0, 0],
      flags: override.flags ?? 0,
      baseColorTexture: override.baseColorTexture ?? 0,
      emissiveTexture: override.emissiveTexture ?? 0,
      uvScale: override.uvScale ?? uvScale,
      uvOffset: override.uvOffset ?? uvOffset,
    };
  }

  switch (material.shadingModel) {
    case "icicle.pbr":
      return {
        baseColor: rgbOf(p.baseColorFactor, [1, 1, 1]),
        roughness: typeof p.roughnessFactor === "number" ? p.roughnessFactor : 1,
        emissive: rgbOf(p.emissiveFactor, [0, 0, 0]),
        flags: 0,
        baseColorTexture: texHandle(p.baseColorTexture, textures),
        emissiveTexture: texHandle(p.emissiveTexture, textures),
        uvScale,
        uvOffset,
      };
    case "icicle.toon": {
      const base = rgbOf(p.baseColorFactor, [1, 1, 1]);
      const shade = rgbOf(p.shadeColorFactor, [0, 0, 0]);
      return {
        baseColor: [
          shade[0] * 0.3 + base[0] * 0.7,
          shade[1] * 0.3 + base[1] * 0.7,
          shade[2] * 0.3 + base[2] * 0.7,
        ],
        roughness: 0.9,
        emissive: rgbOf(p.emissiveFactor, [0, 0, 0]),
        flags: 0,
        baseColorTexture: texHandle(p.baseColorTexture, textures),
        emissiveTexture: texHandle(p.emissiveTexture, textures),
        uvScale,
        uvOffset,
      };
    }
    case "icicle.unlit":
      return {
        baseColor: [0, 0, 0],
        roughness: 1,
        emissive: rgbOf(p.baseColorFactor, [1, 1, 1]),
        flags: 1,
        baseColorTexture: 0,
        emissiveTexture: texHandle(p.baseColorTexture, textures),
        uvScale,
        uvOffset,
      };
    default:
      return {
        baseColor: rgbOf(p.baseColorFactor, [0.5, 0.5, 0.5]),
        roughness: typeof p.roughnessFactor === "number" ? p.roughnessFactor : 0.8,
        emissive: rgbOf(p.emissiveFactor, [0, 0, 0]),
        flags: 0,
        baseColorTexture: texHandle(p.baseColorTexture, textures),
        emissiveTexture: texHandle(p.emissiveTexture, textures),
        uvScale,
        uvOffset,
      };
  }
}

/** WGSL struct definition matching `GiMaterialTable`'s 48-byte per-slot storage buffer. */
export const giMaterialLibrary: ShaderLibrary = {
  name: "icicle_gi_material",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": /* wgsl */ `
struct GiMaterial {
  base_color_roughness: vec4f,
  emissive_flags: vec4f,
  textures_uv: vec4u,
}
`,
  },
};

/**
 * Compact 48-byte-per-slot material summary table aligned 1:1 with `MaterialTable` slots,
 * allowing Global SDF surface injection to sample albedo, roughness and emissive without
 * shading-model shader variants.
 */
export class GiMaterialTable {
  readonly #textures: { handleOf(ref: string): number };
  readonly #slots: Optional<GiSurfaceMaterial>[] = [];
  #dirty = true;
  #buffer: Optional<GPUBuffer>;

  constructor(textures: { handleOf(ref: string): number }) {
    this.#textures = textures;
  }

  get slotCount(): number {
    return this.#slots.length;
  }

  set(
    slot: number,
    material: Material,
    custom?: Optional<(params: Readonly<Record<string, unknown>>) => Partial<GiSurfaceMaterial>>,
  ): void {
    this.#slots[slot] = extractGiMaterial(material, this.#textures, custom);
    this.#dirty = true;
  }

  remove(slot: number): void {
    this.#slots[slot] = undefined;
    this.#dirty = true;
  }

  pack(): Uint32Array {
    const count = Math.max(1, this.#slots.length);
    const bytes = new ArrayBuffer(count * recordWords * 4);
    const f32 = new Float32Array(bytes);
    const u32 = new Uint32Array(bytes);
    for (let i = 0; i < count; i++) {
      const at = i * recordWords;
      const rec = this.#slots[i];
      if (!rec) {
        f32[at + 3] = 1;
        u32[at + 10] = pack2x16f(1, 1);
        continue;
      }
      f32[at] = rec.baseColor[0];
      f32[at + 1] = rec.baseColor[1];
      f32[at + 2] = rec.baseColor[2];
      f32[at + 3] = rec.roughness;
      f32[at + 4] = rec.emissive[0];
      f32[at + 5] = rec.emissive[1];
      f32[at + 6] = rec.emissive[2];
      u32[at + 7] = rec.flags >>> 0;
      u32[at + 8] = rec.baseColorTexture >>> 0;
      u32[at + 9] = rec.emissiveTexture >>> 0;
      u32[at + 10] = pack2x16f(rec.uvScale[0], rec.uvScale[1]);
      u32[at + 11] = pack2x16f(rec.uvOffset[0], rec.uvOffset[1]);
    }
    return u32;
  }

  upload(session: GpuSession): GPUBuffer {
    if (this.#dirty || !this.#buffer) {
      this.#buffer = uploadWords(session, "icicle.giMaterials", this.#buffer, this.pack());
      this.#dirty = false;
    }
    return this.#buffer;
  }
}
