import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { Show } from "solid-js";
import type { AppSessions, Session } from "./app-sessions.ts";
import { m } from "./i18n/i18n.ts";
import { renderHidingOf } from "./render-hiding.ts";
import type { State } from "./state.ts";
import { Banner } from "./ui/banner.tsx";
import { Button } from "./ui/button.tsx";
import type { UndoConflict } from "./undo-stack.ts";

const conflictText = (c: UndoConflict) => ("error" in c ? c.error : m().shell.undoConflict(c));

/**
 * Asks the user for a Scene file's Project path, to open or to save to, in a native dialog with
 * the given title and file filter name: none if cancelled, or the file picked outside the Project.
 */
export type PickScene = (
  purpose: "open" | "save",
  text: { title: string; filter: string },
) => Promise<Optional<{ path: string } | { outside: string }>>;

/** Runs `action` on a click, showing what went wrong. */
const runOn = (session: Session, action: () => Promise<void>) => () =>
  action().catch(session.report);

/** Replaces the World, which leaves nothing to undo or hidden, and ends the Pose Preview. */
export async function replace(
  { timeline, undo }: Session,
  load: () => Promise<void>,
): Promise<void> {
  await timeline?.clear();
  await load();
  undo.clear();
  renderHidingOf(undo).showAll();
}

/** The Edit App's Scene file by name, and whether it has changes not saved yet. */
export function SceneName(props: { session: Session }): JSX.Element {
  const { scene } = props.session;
  return (
    <span class="icicle-scene-name" data-unsaved={String(scene.unsaved())}>
      <Show when={scene.path()} fallback={<span>{m().shell.untitled}</span>}>
        {(path) => <span translate="no">{path().split("/").pop()}</span>}
      </Show>
      {scene.unsaved() && " •"}
    </span>
  );
}

/**
 * What the Scene's commands wait on the user for: a conflict met by an undo or redo of the App
 * shown, and whether to keep the Edit App's World recovered after the Editor crashed.
 */
export function ScenePrompts(props: {
  apps: Pick<AppSessions, "session" | "edit">;
  recovering: State<boolean>;
}): JSX.Element {
  const { apps, recovering } = props;
  return (
    <>
      <Show when={apps.session()} keyed>
        {(session) => (
          <Show when={session.undo.conflict()}>
            {(conflict) => (
              <Banner
                tone="warning"
                role="alertdialog"
                actions={
                  <>
                    <Button onClick={runOn(session, () => session.undo.resolve("force"))}>
                      {m().shell.force}
                    </Button>
                    <Button onClick={runOn(session, () => session.undo.resolve("discard"))}>
                      {m().shell.discard}
                    </Button>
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
        )}
      </Show>
      {/* The recovered World is the Edit App's, during Play too. */}
      <Show when={recovering.get() && apps.edit()} keyed>
        {(session) => (
          <Banner
            tone="warning"
            role="alertdialog"
            actions={
              <>
                <Button onClick={() => recovering.set(false)}>{m().shell.keep}</Button>
                <Button
                  onClick={runOn(session, () => {
                    recovering.set(false);
                    const { scene } = session;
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
        )}
      </Show>
    </>
  );
}
