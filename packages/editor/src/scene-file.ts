import type { InspectionClient, Optional, Scene } from "@icicle-engine/core/protocol-client";
import { m } from "./i18n/i18n.ts";
import { state } from "./state.ts";

/** The Scene file the Edit App's World was opened from and is saved to. */
export interface SceneFile {
  /** The Project path of the Scene; none for a new Scene not saved yet. */
  readonly path: () => Optional<string>;
  /** Whether the World Hash differs from what it was when the Scene was last opened or saved. */
  readonly unsaved: () => boolean;
  /** Replaces the World with the Scene file at `path`. */
  open(path: string): Promise<void>;
  /** Replaces the World with an empty Scene. */
  create(): Promise<void>;
  /** Saves the World to `path`, by default the Scene's own. */
  save(path?: string): Promise<void>;
  /**
   * Rereads the World Hash after the World changed, and once changes to it pause for the
   * recovery delay, saves the World as the Scene's recovery Scene.
   */
  changed(): Promise<void>;
  /** Writes any pending recovery Scene at once and waits for any write in flight to finish. */
  flush(): Promise<void>;
  /**
   * Hears that files moved, as asset.move lists them: the Scene follows its own file, and a Scene
   * with no unsaved change before the move (`wasUnsaved` false) counts as saved with the
   * references the move rewrote, as the files on disk hold them now.
   */
  moved(moves: readonly { from: string; to: string }[], wasUnsaved: boolean): Promise<void>;
}

/** Where the World of the Scene file at `path` is saved to recover it after a crash. */
export const recoveryPath = (path: Optional<string>): string =>
  `.icicle/editor/recovery/${path?.split("/").pop() ?? "untitled.iscene"}`;

/**
 * The Scene at `path` the World holds now: as saved, or `recovered` from its recovery Scene and
 * so unsaved. `report` hears of a recovery save that failed; `recoveryDelay` is in milliseconds.
 */
export async function sceneFile(
  client: InspectionClient,
  path: Optional<string>,
  {
    report = console.error,
    recoveryDelay = 2000,
    recovered = false,
  }: { report?: (error: Error) => void; recoveryDelay?: number; recovered?: boolean } = {},
): Promise<SceneFile> {
  const hash = async () => (await client.call("world.hash")).hash;
  const at = state(path);
  const current = state(await hash());
  // What the file holds is not known after a recovery, only that it is not this.
  const saved = state(recovered ? "" : current.get());
  let pending: Optional<ReturnType<typeof setTimeout>>;
  let writing: Optional<Promise<void>>;
  const saveRecovery = (): Promise<void> => {
    const target = recoveryPath(at.get());
    const next = (writing ?? Promise.resolve())
      .then(() => client.call("scene.save", { path: target }))
      .then(() => undefined, report);
    writing = next;
    void next.finally(() => {
      if (writing === next) writing = undefined;
    });
    return next;
  };
  const cancelPending = () => {
    clearTimeout(pending);
    pending = undefined;
  };
  /** Replaces the World with a Scene that is saved as it is. */
  const load = async (params: { path: string } | { scene: Scene }, path?: string) => {
    cancelPending();
    await client.call("scene.load", { ...params, mode: "replace" });
    at.set(path);
    const now = await hash();
    current.set(now);
    saved.set(now);
  };
  return {
    path: at.get,
    unsaved: () => current.get() !== saved.get(),
    open: (path) => load({ path }, path),
    create: () => load({ scene: { format: "icicle.scene@1", components: {}, entities: [] } }),
    async save(to = at.get()) {
      if (to === undefined) throw new Error(m().shell.noSceneFileError);
      cancelPending();
      await client.call("scene.save", { path: to });
      at.set(to);
      const now = await hash();
      current.set(now);
      saved.set(now);
    },
    async changed() {
      const now = await hash();
      // The Change Feed also reports Components a Step rewrites as they were, like derived ones.
      if (now === current.get()) return;
      current.set(now);
      cancelPending();
      pending = setTimeout(() => {
        pending = undefined;
        void saveRecovery();
      }, recoveryDelay);
    },
    async flush() {
      if (pending !== undefined) {
        cancelPending();
        await saveRecovery();
      } else if (writing) {
        await writing;
      }
    },
    async moved(moves, wasUnsaved) {
      const to = moves.find((m) => m.from === at.get())?.to;
      if (to !== undefined) at.set(to);
      if (wasUnsaved) return;
      const now = await hash();
      current.set(now);
      saved.set(now);
    },
  };
}
