import type { GpuSession } from "@icicle-engine/gpu";
import { uploadWords } from "../storage-words.ts";

/** The engine's samplers: filter × address mode; `nearest` keeps pixel art crisp. */
export type SamplerKind = "linear-repeat" | "linear-clamp" | "nearest-repeat" | "nearest-clamp";

const samplerKinds: readonly SamplerKind[] = [
  "linear-repeat",
  "linear-clamp",
  "nearest-repeat",
  "nearest-clamp",
];

/** Where a texture's pixels live and how to sample them. */
export interface TextureTableEntry {
  /** Index of the Texture Page Group. */
  readonly group: number;
  /** Layer of the texture in the group's array. */
  readonly layer: number;
  readonly sampler: SamplerKind;
}

/**
 * The GPU table a Texture Handle indexes: one `vec4u(group, layer, sampler, 0)` per handle, where
 * `sampler` is the position in linear-repeat, linear-clamp, nearest-repeat, nearest-clamp.
 */
export class TextureTable {
  readonly #handles = new Map<string, number>();
  // Row 0 belongs to handle 0, which means no texture.
  #words = new Uint32Array(4);
  #dirty = true;
  #buffer: GPUBuffer | undefined;

  /** The texture's Texture Handle, allocated on first use and kept for the texture's lifetime. */
  handleOf(ref: string): number {
    let handle = this.#handles.get(ref);
    if (handle === undefined) {
      handle = this.#handles.size + 1;
      this.#handles.set(ref, handle);
      const words = new Uint32Array(4 * (handle + 1));
      words.set(this.#words);
      this.#words = words;
      this.#dirty = true;
    }
    return handle;
  }

  /** Points the texture's handle at where its pixels now live. */
  place(ref: string, { group, layer, sampler }: TextureTableEntry): void {
    const handle = this.handleOf(ref);
    this.#words.set([group, layer, samplerKinds.indexOf(sampler), 0], 4 * handle);
    this.#dirty = true;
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
