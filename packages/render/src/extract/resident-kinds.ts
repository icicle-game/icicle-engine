import type { AssetHandle, JsonObject, Logger } from "@icicle-engine/core";
import type { AssetPlacement } from "../protocol.ts";

/** Assets that took effect, and how. */
export type AssetEvents = readonly { readonly asset: AssetHandle; readonly event: string }[];

/** How an Asset is resident; `reason` is why not all of it is. */
export type Placement = Omit<AssetPlacement, "ref" | "group" | "layer">;

/** What puts the Assets of one Asset Kind on the GPU and takes them off. */
export interface ResidentKind {
  /** The Asset Kind's ID. */
  readonly id: string;
  /**
   * Makes the Asset, ready with `data`, resident in place of what it held. Throws a RangeError with
   * the reason when there is no room for it, and it is then removed as a failed one.
   */
  place(asset: AssetHandle, ref: string, data: unknown): Placement;
  /** Gives back what the Asset held, if anything; it was `released` or else failed. */
  remove(asset: AssetHandle, ref: string, released: boolean): void;
}

/** What the placement reads of the Assets. */
interface PlacedAssets {
  info(asset: AssetHandle): { readonly ref: string };
  get(asset: AssetHandle): unknown;
}

function warning({ placement, size, from, reason }: Placement): string {
  if (placement === "refused") return `is not resident: ${reason}`;
  if (placement === "resident") return `is resident only in part: ${reason}`;
  return `is resident at ${size}×${size} instead of ${from}×${from}: ${reason}`;
}

/** Where the Assets of the resident kinds ended up as their loads and releases took effect. */
export class Placements {
  readonly #assets: PlacedAssets;
  readonly #kinds: ReadonlyMap<string, ResidentKind>;
  readonly #placed = new Map<AssetHandle, AssetPlacement>();

  constructor(assets: PlacedAssets, kinds: readonly ResidentKind[]) {
    this.#assets = assets;
    this.#kinds = new Map(kinds.map((kind) => [kind.id, kind]));
  }

  /** The resident kinds' Asset Kinds. */
  get kinds(): readonly string[] {
    return [...this.#kinds.keys()];
  }

  /** Every Asset that took effect, in the order it first did. */
  [Symbol.iterator](): IterableIterator<[AssetHandle, AssetPlacement]> {
    return this.#placed.entries();
  }

  /**
   * Places or removes the Asset of each event in order. One with no room for it, or for all of it,
   * writes a `warn` to `log`; the Asset itself stays as it is.
   */
  apply(events: AssetEvents, log?: Logger): void {
    for (const { asset, event } of events) {
      const { ref } = this.#assets.info(asset);
      const kind = this.#kinds.get(ref.slice(0, ref.indexOf(":")));
      if (!kind) continue;
      const placement = this.#apply(kind, asset, ref, event);
      this.#placed.set(asset, { ref, ...placement });
      const { placement: _, ...why } = placement;
      if (why.reason !== undefined)
        log?.warn(`${ref} ${warning(placement)}`, { ref, ...why } as JsonObject);
    }
  }

  #apply(kind: ResidentKind, asset: AssetHandle, ref: string, event: string): Placement {
    if (event === "released" || event === "failed") {
      kind.remove(asset, ref, event === "released");
      return { placement: "placeholder" };
    }
    try {
      return kind.place(asset, ref, this.#assets.get(asset));
    } catch (error) {
      if (!(error instanceof RangeError)) throw error;
      kind.remove(asset, ref, false);
      return { placement: "refused", reason: error.message };
    }
  }
}
