import type { Signal } from "@preact/signals";
import type { JSX } from "preact";
import type { Session } from "./panels.tsx";

/** Asks the user for a Scene file's Project path, to open or to save to; none if cancelled. */
export type PickScene = (purpose: "open" | "save") => Promise<string | undefined>;

/**
 * The toolbar's Scene file and Undo Group commands, and the questions they wait on: a conflict
 * met by an undo or redo, and whether to keep the World recovered after the Editor crashed.
 */
export function SceneBar({
  session: { undo, scene, preview, report },
  pickScene,
  recovering,
}: {
  session: Session;
  /** Without it, there is no opening another file or saving to a new one. */
  pickScene: PickScene | undefined;
  recovering: Signal<boolean>;
}): JSX.Element {
  /** Runs `action` on a click, showing what went wrong. */
  const run = (action: () => Promise<void>) => () => action().catch(report);
  /** Replaces the World, which leaves nothing to undo and ends the Pose Preview. */
  const replace = async (load: () => Promise<void>) => {
    await preview?.clear();
    await load();
    undo.clear();
  };
  const pick = async (purpose: "open" | "save", then: (path: string) => Promise<void>) => {
    const path = await pickScene?.(purpose);
    if (path !== undefined) await then(path);
  };
  const name = scene.path.value?.split("/").pop() ?? "untitled";
  return (
    <header>
      <button type="button" onClick={run(() => replace(scene.create))}>
        New
      </button>
      <button
        type="button"
        disabled={!pickScene}
        onClick={run(() => pick("open", (path) => replace(() => scene.open(path))))}
      >
        Open…
      </button>
      <button type="button" disabled={!scene.path.value} onClick={run(() => scene.save())}>
        Save
      </button>
      <button type="button" disabled={!pickScene} onClick={run(() => pick("save", scene.save))}>
        Save As…
      </button>
      <span data-unsaved={String(scene.unsaved.value)}>
        {name}
        {scene.unsaved.value && " •"}
      </span>
      <button type="button" disabled={!undo.undoable.value} onClick={run(undo.undo)}>
        Undo
      </button>
      <button type="button" disabled={!undo.redoable.value} onClick={run(undo.redo)}>
        Redo
      </button>
      {undo.conflict.value && (
        <span role="alertdialog">
          {undo.conflict.value}
          <button type="button" onClick={run(() => undo.resolve("force"))}>
            Force
          </button>
          <button type="button" onClick={run(() => undo.resolve("discard"))}>
            Discard
          </button>
        </span>
      )}
      {recovering.value && (
        <span role="alertdialog">
          The Editor closed unexpectedly; this is the World it had.
          <button
            type="button"
            onClick={() => {
              recovering.value = false;
            }}
          >
            Keep
          </button>
          <button
            type="button"
            onClick={run(() => {
              recovering.value = false;
              const path = scene.path.value;
              return replace(() => (path === undefined ? scene.create() : scene.open(path)));
            })}
          >
            Revert to File
          </button>
        </span>
      )}
    </header>
  );
}
