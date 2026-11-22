import type { InspectionClient, Scene } from "@icicle-engine/core/protocol-client";
import { computed, type ReadonlySignal, signal } from "@preact/signals";

/** The Scene file the Edit App's World was opened from and is saved to. */
export interface SceneFile {
  /** The Project path of the Scene; none for a new Scene not saved yet. */
  readonly path: ReadonlySignal<string | undefined>;
  /** Whether the World Hash differs from what it was when the Scene was last opened or saved. */
  readonly unsaved: ReadonlySignal<boolean>;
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
}

/** Where the World of the Scene file at `path` is saved to recover it after a crash. */
export const recoveryPath = (path: string | undefined): string =>
  `.icicle/editor/recovery/${path?.split("/").pop() ?? "untitled.scene.json"}`;

/**
 * The Scene at `path` the World holds now: as saved, or `recovered` from its recovery Scene and
 * so unsaved. `report` hears of a recovery save that failed; `recoveryDelay` is in milliseconds.
 */
export async function sceneFile(
  client: InspectionClient,
  path: string | undefined,
  {
    report = console.error,
    recoveryDelay = 2000,
    recovered = false,
  }: { report?: (error: Error) => void; recoveryDelay?: number; recovered?: boolean } = {},
): Promise<SceneFile> {
  const hash = async () => (await client.call("world.hash")).hash;
  const at = signal(path);
  const current = signal(await hash());
  // What the file holds is not known after a recovery, only that it is not this.
  const saved = signal(recovered ? "" : current.value);
  let pending: ReturnType<typeof setTimeout> | undefined;
  /** Replaces the World with a Scene that is saved as it is. */
  const load = async (params: { path: string } | { scene: Scene }, path?: string) => {
    await client.call("scene.load", { ...params, mode: "replace" });
    at.value = path;
    saved.value = current.value = await hash();
  };
  return {
    path: at,
    unsaved: computed(() => current.value !== saved.value),
    open: (path) => load({ path }, path),
    create: () => load({ scene: { format: "icicle.scene@1", components: {}, entities: [] } }),
    async save(to = at.value) {
      if (to === undefined) throw new Error("The Scene has no file to save to yet.");
      await client.call("scene.save", { path: to });
      at.value = to;
      saved.value = current.value = await hash();
    },
    async changed() {
      const now = await hash();
      // The Change Feed also reports Components a Step rewrites as they were, like derived ones.
      if (now === current.value) return;
      current.value = now;
      clearTimeout(pending);
      pending = setTimeout(() => {
        client.call("scene.save", { path: recoveryPath(at.value) }).catch(report);
      }, recoveryDelay);
    },
  };
}
