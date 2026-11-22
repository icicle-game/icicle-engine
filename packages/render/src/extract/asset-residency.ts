import type { AssetHandle, AssetStore } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { Material } from "../materials/material.ts";
import type { MaterialTable } from "../materials/material-table.ts";
import type { BakedMesh } from "../pools/baked-mesh.ts";
import type { GeometryMesh, GeometryPool } from "../pools/geometry-pool.ts";
import type { InstancePool } from "../pools/instance-pool.ts";
import type { BakedTexture } from "../textures/baked-texture.ts";
import type { TexturePages } from "../textures/texture-pages.ts";
import type { TextureTable, TextureTableEntry } from "../textures/texture-table.ts";
import type { MeshExtractTarget, ResolvedMesh } from "./mesh-renderer.ts";

export interface AssetResidencyOptions {
  readonly session: GpuSession;
  readonly assets: AssetStore;
  readonly pages: TexturePages;
  /** Textures are placed in it by reference string; give it `pages.white` for those not placed yet. */
  readonly textures: TextureTable;
  readonly geometry: GeometryPool;
  /** Resolves texture params through `textures`. */
  readonly materials: MaterialTable;
  readonly instances: InstancePool;
}

/**
 * Keeps Meshes, Textures and Materials resident on the GPU as their loads take effect: Meshes in
 * the Geometry Pool, Textures in the Texture Pages behind the Texture Table, Materials in the
 * Material Table. A reload replaces what was there under the same handles; a Texture that fails
 * samples as magenta. Uploading replaces a Mesh's or Texture's data in the Assets with where it
 * now lives, dropping the CPU copy. As the MeshExtract target, it resolves MeshRenderers.
 */
export class AssetResidency implements MeshExtractTarget {
  readonly session: GpuSession;
  readonly instances: InstancePool;
  readonly #options: AssetResidencyOptions;
  readonly #textures = new Map<AssetHandle, TextureTableEntry>();
  readonly #meshes = new Map<
    AssetHandle,
    { readonly mesh: GeometryMesh; readonly materials: readonly AssetHandle[] }
  >();
  readonly #materials = new Map<AssetHandle, number>();

  constructor(options: AssetResidencyOptions) {
    this.#options = options;
    this.session = options.session;
    this.instances = options.instances;
  }

  resolve(mesh: AssetHandle, material: AssetHandle): ResolvedMesh | undefined {
    const resident = this.#meshes.get(mesh);
    if (!resident) return undefined;
    const handles = material === 0 ? resident.materials : resident.materials.map(() => material);
    const slots = handles.map((h) => this.#materials.get(h));
    if (slots.some((slot) => slot === undefined)) return undefined;
    return { mesh: resident.mesh, materials: slots as number[] };
  }

  apply(events: readonly { readonly asset: AssetHandle; readonly event: string }[]): void {
    const { assets, pages, textures, geometry, materials } = this.#options;
    for (const { asset, event } of events) {
      const { ref } = assets.info(asset);
      const failed = event === "failed";
      const data = assets.get(asset);
      switch (ref.slice(0, ref.indexOf(":"))) {
        case "icicle.texture": {
          const old = this.#textures.get(asset);
          if (old) pages.remove(old);
          this.#textures.delete(asset);
          if (failed) {
            textures.place(ref, pages.magenta);
            break;
          }
          const entry = pages.add(data as BakedTexture);
          textures.place(ref, entry);
          this.#textures.set(asset, entry);
          assets.replace(asset, entry);
          break;
        }
        case "icicle.mesh": {
          const old = this.#meshes.get(asset);
          if (old) geometry.release(old.mesh);
          this.#meshes.delete(asset);
          if (failed) break;
          const baked = data as BakedMesh;
          const mesh = geometry.add(baked);
          // Already requested by the Mesh's decode, so these only look the Handles up.
          const defaults = baked.sections.map((s) => assets.load(s.material));
          this.#meshes.set(asset, { mesh, materials: defaults });
          assets.replace(asset, mesh);
          break;
        }
        case "icicle.material": {
          const slot = this.#materials.get(asset);
          if (failed) {
            if (slot !== undefined) materials.remove(slot);
            this.#materials.delete(asset);
            break;
          }
          // Texture params refer to Textures by their canonical reference, as they are placed.
          const material = data as Material;
          const params = Object.fromEntries(
            Object.entries(material.params).map(([name, value]) => [
              name,
              typeof value === "string" && value.startsWith("icicle.texture:")
                ? assets.canonical(value)
                : value,
            ]),
          );
          const resident = { ...material, params };
          if (slot === undefined) this.#materials.set(asset, materials.add(resident));
          else materials.set(slot, resident);
          break;
        }
      }
    }
  }
}
