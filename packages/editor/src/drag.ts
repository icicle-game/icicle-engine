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
 * browser hides what a drag carries; the Editor's windows share it. `asset` is none for a file
 * that drops nothing; `entities` are the rows dragged in the Entity tree, by number.
 */
export type Dragged =
  | {
      readonly kind: "asset";
      readonly path: string;
      readonly asset: Promise<DroppedAsset | undefined>;
    }
  | { readonly kind: "entities"; readonly entities: readonly number[] };

export const dragged: State<Dragged | undefined> = state(undefined);
