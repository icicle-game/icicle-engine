import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import { GiMaterialTable } from "../gi/gi-material-table.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { uploadWords } from "../storage-words.ts";
import type { Material } from "./material.ts";
import { type DrawBucketSpec, drawBucketSpec, type MaterialPass } from "./material-pass.ts";
import { baseOf, texture } from "./material-schema.ts";
import { checkBindings, type OutlineReach, type ShadingModel } from "./shading-model.ts";

export interface MaterialTableOptions {
  readonly models: Iterable<ShadingModel>;
  /** A header lists the Material's Draw Bucket in each of these, by position. */
  readonly passes: readonly MaterialPass[];
  /** Resolves texture params to the Texture Handles stored in the table. */
  readonly textures: { handleOf(ref: string): number };
}

export interface ShadingBinSpec {
  readonly key: string;
  readonly modelId: string;
  readonly switches: readonly string[];
}

interface Slot {
  readonly material: Material;
  readonly model: ShadingModel;
  /** Dense Draw Bucket number per Material Pass, or `noDrawBucket`. */
  readonly buckets: readonly number[];
  /** Dense Shading Model + switch variant bin index for Visibility Buffer classification. */
  readonly shadingBin: number;
}

const headerRows = 2;
// Word 0: params row, word 1: alpha cutoff, word 2: flags (bit 0 additive, bit 1 doubleSided, bit 2 reactive, bits 16..31 shadingBin); rest: Draw Buckets.
const firstBucketWord = 3;
const maxPasses = 4 * headerRows - firstBucketWord;
const noDrawBucket = 0xffffffff;

/**
 * Decodes Material Table headers: `header(&table, slot)` gives the params row for `<id>_params::load`,
 * alpha cutoff, additive/double-sided/reactive flags and shading bin; `draw_bucket(&table, slot, pass_index)`
 * the Draw Bucket number, or `no_draw_bucket`.
 */
export const materialTableLibrary: ShaderLibrary = {
  name: "icicle_material_table",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": /* wgsl */ `
const no_draw_bucket = ${noDrawBucket}u;

struct MaterialHeader {
  params: u32,
  alpha_cutoff: f32,
  additive: bool,
  double_sided: bool,
  reactive: bool,
  shading_bin: u32,
}

fn header(table: ptr<storage, array<vec4u>, read>, slot: u32) -> MaterialHeader {
  let row = (*table)[${headerRows}u * slot];
  return MaterialHeader(
    row.x,
    bitcast<f32>(row.y),
    (row.z & 1u) != 0u,
    (row.z & 2u) != 0u,
    (row.z & 4u) != 0u,
    row.z >> 16u,
  );
}

fn draw_bucket(table: ptr<storage, array<vec4u>, read>, slot: u32, pass_index: u32) -> u32 {
  let word = ${4 * headerRows}u * slot + ${firstBucketWord}u + pass_index;
  return (*table)[word / 4u][word % 4u];
}
`,
  },
};

/**
 * Every Material's record in one `array<vec4u>` storage buffer: a header per slot, indexed by slot,
 * then the params records grouped by Shading Model.
 */
export class MaterialTable {
  /** Compact 48B/slot GI material table aligned 1:1 with this Material Table's slots. */
  readonly giMaterials: GiMaterialTable;
  readonly #models = new Map<string, ShadingModel>();
  readonly #passes: readonly MaterialPass[];
  readonly #textures: MaterialTableOptions["textures"];
  readonly #slots: Optional<Slot>[] = [];
  readonly #images = new Map<number, readonly number[]>();
  readonly #free: number[] = [];
  readonly #bucketNumbers = new Map<string, number>();
  readonly #drawBuckets: string[] = [];
  readonly #drawBucketSpecs: DrawBucketSpec[] = [];
  readonly #shadingBinNumbers = new Map<string, number>();
  readonly #shadingBins: ShadingBinSpec[] = [];
  #bucketsVersion = 0;
  #dirty = true;
  #buffer: Optional<GPUBuffer>;

  constructor({ models, passes, textures }: MaterialTableOptions) {
    if (passes.length > maxPasses) {
      throw new Error(
        `${passes.length} Material Passes are given, but a Material Table header has room for at most ${maxPasses}.`,
      );
    }
    for (const model of models) {
      checkBindings(model);
      this.#models.set(model.id, model);
    }
    this.#passes = passes;
    this.#textures = textures;
    this.giMaterials = new GiMaterialTable(textures);
  }

  /** The images each slot's Material samples, by slot; slots sampling none are left out. */
  get images(): ReadonlyMap<number, readonly number[]> {
    return this.#images;
  }

  /** Text keys of the Draw Buckets; a header refers to one by its index here. */
  get drawBuckets(): readonly string[] {
    return this.#drawBuckets;
  }

  /** Structured specs of the Draw Buckets, aligned by index with `drawBuckets`. */
  get drawBucketSpecs(): readonly DrawBucketSpec[] {
    return this.#drawBucketSpecs;
  }

  /** Unique `(modelId, switches)` bins for Visibility Buffer tile classification. */
  get shadingBins(): readonly ShadingBinSpec[] {
    return this.#shadingBins;
  }

  /** The shading bin index of the Material in `slot`, or undefined if empty. */
  shadingBinOf(slot: number): Optional<number> {
    return this.#slots[slot]?.shadingBin;
  }

  /** Monotonic version incremented whenever a slot's Draw Buckets may have changed. */
  get bucketsVersion(): number {
    return this.#bucketsVersion;
  }

  /** The Draw Bucket number of the Material in `slot` in the pass at index `pass` of `passes`; nothing when it takes no part there or the slot is empty. */
  drawBucketOf(slot: number, pass: number): Optional<number> {
    const bucket = this.#slots[slot]?.buckets[pass];
    return bucket === noDrawBucket ? undefined : bucket;
  }

  /** Whether the Material's Shading Model is in the table and takes part in one of its Material Passes. */
  takesPart(material: Material): boolean {
    const model = this.#models.get(material.shadingModel);
    return (
      !!model && this.#passes.some((pass) => drawBucketSpec(pass, model, material) !== undefined)
    );
  }

  /**
   * How far the Hull Outline of the Material in `slot` reaches past its Mesh: nowhere when no
   * Material Pass requiring `outline_extent` draws it; undefined when that reach is unknown.
   */
  outlineReach(slot: number): Optional<OutlineReach> {
    const entry = this.#slots[slot];
    if (!entry) return undefined;
    const outlined = this.#passes.some(
      (pass, i) => pass.requires?.includes("outline_extent") && entry.buckets[i] !== noDrawBucket,
    );
    return outlined ? entry.model.outlineReach?.(entry.material.params) : { world: 0, screen: 0 };
  }

  /** Stores a Material and returns its slot, which stays the same until `remove`. */
  add(material: Material): number {
    const slot = this.#free.pop() ?? this.#slots.length;
    this.set(slot, material);
    this.#dirty = true;
    return slot;
  }

  /** Replaces the Material in a slot; only that record changes. */
  set(slot: number, material: Material): void {
    const entry = this.#slot(material);
    this.#slots[slot] = entry;
    this.giMaterials.set(slot, material, entry.model.giSurface);
    const images = Object.values(material.params).flatMap((v) =>
      typeof v === "string" && v.startsWith("icicle.image:") ? [Number(v.slice(13))] : [],
    );
    if (images.length > 0) this.#images.set(slot, images);
    else this.#images.delete(slot);
    this.#bucketsVersion++;
    this.#dirty = true;
  }

  remove(slot: number): void {
    this.#slots[slot] = undefined;
    this.giMaterials.remove(slot);
    this.#images.delete(slot);
    this.#free.push(slot);
    this.#bucketsVersion++;
    this.#dirty = true;
  }

  /** Writes the table to the GPU if it changed; the returned buffer replaces the previous one when it grows. */
  upload(session: GpuSession): GPUBuffer {
    if (this.#dirty || !this.#buffer) {
      // shortcut: repacks and uploads the whole table on any change; write single records once tables get big.
      this.#buffer = uploadWords(session, "icicle.materials", this.#buffer, this.#pack());
      this.#dirty = false;
    }
    return this.#buffer;
  }

  #slot(material: Material): Slot {
    const model = this.#models.get(material.shadingModel);
    if (!model) throw new Error(`Shading Model ${material.shadingModel} is not registered.`);
    const buckets = this.#passes.map((pass) => {
      const spec = drawBucketSpec(pass, model, material);
      if (!spec) return noDrawBucket;
      let number = this.#bucketNumbers.get(spec.key);
      if (number === undefined) {
        number = this.#bucketNumbers.size;
        this.#bucketNumbers.set(spec.key, number);
        this.#drawBuckets.push(spec.key);
        this.#drawBucketSpecs.push(spec);
      }
      return number;
    });
    const activeSwitches = model.switches.filter((name) => Boolean(material.switches[name]));
    const binKey = `${model.id}/${activeSwitches.join(",")}`;
    let shadingBin = this.#shadingBinNumbers.get(binKey);
    if (shadingBin === undefined) {
      shadingBin = this.#shadingBins.length;
      this.#shadingBinNumbers.set(binKey, shadingBin);
      this.#shadingBins.push({ key: binKey, modelId: model.id, switches: activeSwitches });
    }
    return { material, model, buckets, shadingBin };
  }

  #pack(): Uint32Array {
    const bases = new Map<Slot, number>();
    let rows = headerRows * this.#slots.length;
    for (const model of this.#models.values()) {
      for (const slot of this.#slots) {
        if (slot?.model !== model) continue;
        bases.set(slot, rows);
        rows += Math.max(1, model.layout.size / 16);
      }
    }
    const bytes = new ArrayBuffer(16 * rows);
    const words = {
      u32: new Uint32Array(bytes),
      f32: new Float32Array(bytes),
      i32: new Int32Array(bytes),
    };
    this.#slots.forEach((slot, index) => {
      const header = 4 * headerRows * index;
      // Instances may still point at a removed Material's slot; they draw nowhere.
      words.u32.fill(noDrawBucket, header + firstBucketWord, header + 4 * headerRows);
      if (!slot) return;
      const base = bases.get(slot) ?? 0;
      words.u32[header] = base;
      words.f32[header + 1] = slot.material.renderState.alphaCutoff;
      const reactive = Boolean(slot.material.renderState.reactive) || this.#images.has(index);
      words.u32[header + 2] =
        Number(slot.material.renderState.additive) |
        (Number(slot.material.renderState.doubleSided) << 1) |
        (Number(reactive) << 2) |
        ((slot.shadingBin & 0xffff) << 16);
      words.u32.set(slot.buckets, header + firstBucketWord);
      for (const [name, field] of Object.entries(slot.model.schema)) {
        const at = 4 * base + (slot.model.layout.offsets[name] ?? 0) / 4;
        const value = slot.material.params[name];
        if (baseOf(field) === texture) {
          words.u32[at] = typeof value === "string" ? this.#textures.handleOf(value) : 0;
        } else {
          field.write(words, at, value);
        }
      }
    });
    return words.u32;
  }
}
