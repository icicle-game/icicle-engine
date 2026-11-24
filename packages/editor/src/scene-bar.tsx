import type { JSX } from "@solidjs/web";
import { Show } from "solid-js";
import type { Session } from "./app-sessions.ts";
import { m } from "./i18n/i18n.ts";
import type { State } from "./state.ts";
import { Redo2, Undo2 } from "./theme/icons.ts";
import { Banner } from "./ui/banner.tsx";
import { Button, IconButton } from "./ui/button.tsx";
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

/** Runs `action` on a click, showing what went wrong. */
const runOn = (session: Session, action: () => Promise<void>) => () =>
  action().catch(session.report);

/** Replaces the World, which leaves nothing to undo and ends the Pose Preview. */
async function replace({ preview, undo }: Session, load: () => Promise<void>): Promise<void> {
  await preview?.clear();
  await load();
  undo.clear();
}

/** The toolbar's Scene file and Undo Group commands. */
export function SceneBar(props: {
  session: Session;
  /** Without it, there is no opening another file or saving to a new one. */
  pickScene: PickScene | undefined;
}): JSX.Element {
  const { session, pickScene } = props;
  const { undo, scene } = session;
  const run = (action: () => Promise<void>) => runOn(session, action);
  const swap = (load: () => Promise<void>) => replace(session, load);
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
      <Button onClick={run(() => swap(scene.create))}>{m().shell.newScene}</Button>
      <Button
        disabled={!pickScene}
        onClick={run(() => pick("open", (path) => swap(() => scene.open(path))))}
      >
        {m().shell.openScene}
      </Button>
      <Button disabled={!scene.path()} onClick={run(() => scene.save())}>
        {m().shell.saveScene}
      </Button>
      <Button disabled={!pickScene} onClick={run(() => pick("save", scene.save))}>
        {m().shell.saveSceneAs}
      </Button>
      <span data-unsaved={String(scene.unsaved())}>
        <Show when={scene.path()} fallback={<span>{m().shell.untitled}</span>}>
          {(path) => <span translate="no">{path().split("/").pop()}</span>}
        </Show>
        {scene.unsaved() && " •"}
      </span>
      <IconButton label={m().shell.undo} disabled={!undo.undoable()} onClick={run(undo.undo)}>
        <Undo2 />
      </IconButton>
      <IconButton label={m().shell.redo} disabled={!undo.redoable()} onClick={run(undo.redo)}>
        <Redo2 />
      </IconButton>
    </header>
  );
}

/**
 * What the Scene bar's commands wait on the user for: a conflict met by an undo or redo, and
 * whether to keep the World recovered after the Editor crashed.
 */
export function ScenePrompts(props: { session: Session; recovering: State<boolean> }): JSX.Element {
  const { session, recovering } = props;
  const { undo, scene } = session;
  const run = (action: () => Promise<void>) => runOn(session, action);
  return (
    <>
      <Show when={undo.conflict()}>
        {(conflict) => (
          <Banner
            tone="warning"
            role="alertdialog"
            actions={
              <>
                <Button onClick={run(() => undo.resolve("force"))}>{m().shell.force}</Button>
                <Button onClick={run(() => undo.resolve("discard"))}>{m().shell.discard}</Button>
              </>
            }
          >
            {/* The engine's own error, where it does not say which Component. */}
            <span translate={"error" in conflict() ? "no" : undefined}>
              {conflictText(conflict())}
            </span>
          </Banner>
        )}
      </Show>
      <Show when={recovering.get()}>
        <Banner
          tone="warning"
          role="alertdialog"
          actions={
            <>
              <Button onClick={() => recovering.set(false)}>{m().shell.keep}</Button>
              <Button
                onClick={run(() => {
                  recovering.set(false);
                  const path = scene.path();
                  return replace(session, () =>
                    path === undefined ? scene.create() : scene.open(path),
                  );
                })}
              >
                {m().shell.revertToFile}
              </Button>
            </>
          }
        >
          <span>{m().shell.recovered}</span>
        </Banner>
      </Show>
    </>
  );
}
