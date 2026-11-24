import type { JSX } from "@solidjs/web";
import { Show } from "solid-js";
import type { Session } from "./app-sessions.ts";
import { m } from "./i18n/i18n.ts";
import type { State } from "./state.ts";
import type { UndoConflict } from "./undo-stack.ts";

const conflictText = (c: UndoConflict) => ("error" in c ? c.error : m().shell.undoConflict(c));

/**
 * Asks the user for a Scene file's Project path, to open or to save to, in a native dialog with
 * the given title and file filter name: none if cancelled, or the file picked outside the Project.
 */
export type PickScene = (
  purpose: "open" | "save",
  text: { title: string; filter: string },
) => Promise<{ path: string } | { outside: string } | undefined>;

/**
 * The toolbar's Scene file and Undo Group commands, and the questions they wait on: a conflict
 * met by an undo or redo, and whether to keep the World recovered after the Editor crashed.
 */
export function SceneBar(props: {
  session: Session;
  /** Without it, there is no opening another file or saving to a new one. */
  pickScene: PickScene | undefined;
  recovering: State<boolean>;
}): JSX.Element {
  const { session, pickScene, recovering } = props;
  const { undo, scene, preview, report } = session;
  /** Runs `action` on a click, showing what went wrong. */
  const run = (action: () => Promise<void>) => () => action().catch(report);
  /** Replaces the World, which leaves nothing to undo and ends the Pose Preview. */
  const replace = async (load: () => Promise<void>) => {
    await preview?.clear();
    await load();
    undo.clear();
  };
  const pick = async (purpose: "open" | "save", then: (path: string) => Promise<void>) => {
    const title = purpose === "open" ? m().shell.openSceneTitle : m().shell.saveSceneTitle;
    const picked = await pickScene?.(purpose, { title, filter: m().shell.sceneFilter });
    // Host IO stays within the Project; a path outside it would only fail there.
    if (picked && "outside" in picked)
      throw new Error(m().shell.outsideProjectError({ path: picked.outside }));
    if (picked) await then(picked.path);
  };
  return (
    <header>
      <button type="button" onClick={run(() => replace(scene.create))}>
        {m().shell.newScene}
      </button>
      <button
        type="button"
        disabled={!pickScene}
        onClick={run(() => pick("open", (path) => replace(() => scene.open(path))))}
      >
        {m().shell.openScene}
      </button>
      <button type="button" disabled={!scene.path()} onClick={run(() => scene.save())}>
        {m().shell.saveScene}
      </button>
      <button type="button" disabled={!pickScene} onClick={run(() => pick("save", scene.save))}>
        {m().shell.saveSceneAs}
      </button>
      <span data-unsaved={String(scene.unsaved())}>
        <Show when={scene.path()} fallback={<span>{m().shell.untitled}</span>}>
          {(path) => <span translate="no">{path().split("/").pop()}</span>}
        </Show>
        {scene.unsaved() && " •"}
      </span>
      <button type="button" disabled={!undo.undoable()} onClick={run(undo.undo)}>
        {m().shell.undo}
      </button>
      <button type="button" disabled={!undo.redoable()} onClick={run(undo.redo)}>
        {m().shell.redo}
      </button>
      <Show when={undo.conflict()}>
        {(conflict) => (
          <span role="alertdialog">
            {/* The engine's own error, where it does not say which Component. */}
            <span translate={"error" in conflict() ? "no" : undefined}>
              {conflictText(conflict())}
            </span>
            <button type="button" onClick={run(() => undo.resolve("force"))}>
              {m().shell.force}
            </button>
            <button type="button" onClick={run(() => undo.resolve("discard"))}>
              {m().shell.discard}
            </button>
          </span>
        )}
      </Show>
      <Show when={recovering.get()}>
        <span role="alertdialog">
          <span>{m().shell.recovered}</span>
          <button type="button" onClick={() => recovering.set(false)}>
            {m().shell.keep}
          </button>
          <button
            type="button"
            onClick={run(() => {
              recovering.set(false);
              const path = scene.path();
              return replace(() => (path === undefined ? scene.create() : scene.open(path)));
            })}
          >
            {m().shell.revertToFile}
          </button>
        </span>
      </Show>
    </header>
  );
}
