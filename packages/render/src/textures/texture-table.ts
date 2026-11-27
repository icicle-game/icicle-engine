import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import { uploadWords } from "../storage-words.ts";

/** The engine's samplers: filter × address mode; `nearest` keeps pixel art crisp. */
export type SamplerKind = "linear-repeat" | "linear-clamp" | "nearest-repeat" | "nearest-clamp";

export const samplerKinds: readonly SamplerKind[] = [
  "linear-repeat",
  "linear-clamp",
  "nearest-repeat",
  "nearest-clamp",
];

/** A region of a Texture Page in UV units: its top-left corner and size. */
export interface UvRect {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

/** Where a texture's pixels live and how to sample them. */
export interface TextureTableEntry {
  /** Index of the Texture Page Group. */
  readonly group: number;
  /** Layer of the texture in the group's array. */
  readonly layer: number;
  readonly sampler: SamplerKind;
  /** The texture's region of the page; the whole page by default. */
  readonly rect?: UvRect;
  /** Its source pixels over its Pixels Per Unit: a zero-sized Sprite's size in meters. */
  readonly size?: readonly [number, number];
}

const rows = 2;
const wholePage: UvRect = { x: 0, y: 0, width: 1, height: 1 };

/**
 * The GPU table a Texture Handle indexes: two rows per handle, `vec4u(group, layer, sampler, 0)`
 * and the UV rectangle as `vec4f(x, y, width, height)`, where `sampler` is the position in
 * linear-repeat, linear-clamp, nearest-repeat, nearest-clamp.
 */
export class TextureTable {
  readonly #handles = new Map<string, number>();
  #unplaced: Optional<TextureTableEntry>;
  readonly #entries: Optional<TextureTableEntry>[] = [];
  // Rows of handle 0, which means no texture.
  #words = new Uint32Array(4 * rows);
  #dirty = true;
  #buffer: Optional<GPUBuffer>;

  /** A texture not placed yet samples as `unplaced`, such as a white pixel; by default as nothing. */
  constructor(unplaced?: TextureTableEntry) {
    this.#unplaced = unplaced;
  }

  /** The texture's Texture Handle, allocated on first use and kept for the texture's lifetime. */
  handleOf(ref: string): number {
    let handle = this.#handles.get(ref);
    if (handle === undefined) {
      handle = this.#handles.size + 1;
      this.#handles.set(ref, handle);
      const words = new Uint32Array(4 * rows * (handle + 1));
      words.set(this.#words);
      this.#words = words;
      this.#dirty = true;
      if (this.#unplaced) this.place(ref, this.#unplaced);
    }
    return handle;
  }

  /** Points the texture's handle at where its pixels now live. */
  place(ref: string, entry: TextureTableEntry): void {
    const { group, layer, sampler, rect = wholePage } = entry;
    const handle = this.handleOf(ref);
    const at = 4 * rows * handle;
    this.#words.set([group, layer, samplerKinds.indexOf(sampler), 0], at);
    new Float32Array(this.#words.buffer).set([rect.x, rect.y, rect.width, rect.height], at + 4);
    this.#entries[handle] = entry;
    this.#dirty = true;
  }

  /** Points every handle placed at a key of `moves`, and textures not placed yet, at its value. */
  move(moves: ReadonlyMap<TextureTableEntry, TextureTableEntry>): void {
    if (this.#unplaced) this.#unplaced = moves.get(this.#unplaced) ?? this.#unplaced;
    for (const [ref, handle] of this.#handles) {
      const to = moves.get(this.#entries[handle] as TextureTableEntry);
      if (to) this.place(ref, to);
    }
  }

  /** The size in meters of the texture a handle points at; zero when it has none. */
  sizeOf(handle: number): readonly [number, number] {
    return this.#entries[handle]?.size ?? [0, 0];
  }

  /** Writes changed entries to the GPU; the returned buffer replaces the previous one when it grows. */
  upload(session: GpuSession): GPUBuffer {
    if (this.#dirty || !this.#buffer) {
      this.#buffer = uploadWords(session, "icicle.textures", this.#buffer, this.#words);
      this.#dirty = false;
    }
    return this.#buffer;
  }
}
