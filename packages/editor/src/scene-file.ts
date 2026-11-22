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
   * Rereads the World Hash after the World changed, and once changes pause for the recovery
   * delay, saves the World as the Scene's recovery Scene.
   */
  changed(): Promise<void>;
  /** Replaces the World with the Scene's recovery Scene, which stays unsaved. */
  recover(): Promise<void>;
}

/**
 * The Scene at `path` the World holds now, as saved. `report` hears of a recovery save that
 * failed; `recoveryDelay` is in milliseconds.
 */
export async function sceneFile(
  client: InspectionClient,
  path: string | undefined,
  { report = console.error, recoveryDelay = 2000 } = {} as {
    report?: (error: Error) => void;
    recoveryDelay?: number;
  },
): Promise<SceneFile> {
  const hash = async () => (await client.call("world.hash")).hash;
  const at = signal(path);
  const saved = signal(await hash());
  const current = signal(saved.value);
  /** `.icicle/editor/recovery/<file name>`, for each Scene file. */
  const recovery = () =>
    `.icicle/editor/recovery/${at.value?.split("/").pop() ?? "untitled.scene.json"}`;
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
      clearTimeout(pending);
      pending = setTimeout(() => {
        client.call("scene.save", { path: recovery() }).catch(report);
      }, recoveryDelay);
      current.value = await hash();
    },
    async recover() {
      await client.call("scene.load", { path: recovery(), mode: "replace" });
      current.value = await hash();
    },
  };
}
