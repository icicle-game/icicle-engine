import type { Optional } from "@icicle-engine/core/protocol-client";
import { type State, state } from "./state.ts";

/** An Asset as a drop takes it. */
export interface DroppedAsset {
  /** "<Asset Kind>:<Asset Path>", as a Component field takes it. */
  readonly ref: string;
  readonly kind: string;
  /** The Scene Id base for an Entity made from it. */
  readonly name: string;
}

/**
 * What is being dragged inside the Editor, for drop targets to judge during dragover, when the
 * browser hides what a drag carries; the Editor's windows share it. An `asset` is a file's or an
 * Asset's Asset Path, its `asset` none for a file that drops nothing; a `folder` is the asset
 * panel's folder, which no viewport or tree takes; `entities` are the rows dragged in the Entity
 * tree, by number.
 */
export type Dragged =
  | {
      readonly kind: "asset";
      readonly path: string;
      readonly asset: Promise<Optional<DroppedAsset>>;
    }
  | { readonly kind: "folder"; readonly path: string }
  | { readonly kind: "entities"; readonly entities: readonly number[] };

export const dragged: State<Optional<Dragged>> = state(undefined);
