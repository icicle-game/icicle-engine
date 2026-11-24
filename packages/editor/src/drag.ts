import { type State, state } from "./state.ts";

/**
 * What is being dragged inside the Editor, for drop targets to judge during dragover, when the
 * browser hides what a drag carries; the Editor's windows share it. An `asset` is a file's or an
 * Asset's Asset Path; a `folder` is the asset panel's folder, which no viewport or tree takes.
 */
export type Dragged =
  | { readonly kind: "asset"; readonly path: string }
  | { readonly kind: "folder"; readonly path: string };

export const dragged: State<Dragged | undefined> = state(undefined);
