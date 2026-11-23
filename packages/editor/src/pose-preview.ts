import {
  type EntityRef,
  IcicleError,
  type InspectionClient,
  type InspectionMethods,
  type PosePreviewState,
} from "@icicle-engine/core/protocol-client";
import { batch, computed, type ReadonlySignal, signal } from "@preact/signals";

const CLIP_KIND = "icicle.animationClip";

type Subscribe = (
  entity: EntityRef,
  receive: (result: InspectionMethods["animation.preview_state"]["result"]) => void,
) => Promise<() => void>;

/** The Pose Preview of the selected Scene Instance in the Edit App. */
export interface PosePreview {
  readonly clips: ReadonlySignal<readonly string[]>;
  readonly clip: ReadonlySignal<string | undefined>;
  readonly duration: ReadonlySignal<number | undefined>;
  readonly time: ReadonlySignal<number | undefined>;
  /** The native slider follows the latest input until the App replies. */
  readonly sliderTime: ReadonlySignal<number | undefined>;
  readonly ready: ReadonlySignal<boolean>;
  readonly supported: ReadonlySignal<boolean>;
  /** What the preview waits for, or what went wrong. */
  readonly status: ReadonlySignal<string>;
  target(entity: EntityRef | undefined, scene?: string): Promise<void>;
  pick(clip: string): Promise<void>;
  scrub(time: number): Promise<void>;
  clear(): Promise<void>;
  /** Cancels pending Editor input when leaving Edit Mode. */
  cancelPending(): void;
  /** Retires this App's preview when the Session is replaced. */
  dispose(): void;
}

const sourceOf = (ref: string) => ref.slice(ref.indexOf(":") + 1).split("#", 1)[0] as string;
const after = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

function ignoreMissingAnimation(e: unknown): void {
  if (!(e instanceof IcicleError && e.kind === "icicle.method_not_found")) throw e;
}

export async function clearPosePreview(client: InspectionClient): Promise<void> {
  await client.call("animation.clear_preview").catch(ignoreMissingAnimation);
}

export function posePreview(
  client: InspectionClient,
  subscribe: Subscribe,
  instance?: string,
): PosePreview {
  const availableClips = signal<readonly string[]>([]);
  const snapshot = signal<PosePreviewState | undefined>(undefined);
  const problem = signal("");
  const subscriptionError = signal("");
  const picking = signal<string | undefined>(undefined);
  const sliding = signal<number | undefined>(undefined);
  const pose = computed(() => {
    const state = snapshot.value;
    if (state?.preview?.entity === state?.instance?.entity) return state?.preview ?? undefined;
  });
  const clip = computed(() => picking.value ?? pose.value?.clip);
  const ready = computed(() => snapshot.value?.instance?.state === "ready");
  const time = computed(() => (picking.value === undefined ? pose.value?.time : undefined));
  let entity: EntityRef | undefined;
  let stop: (() => void) | undefined;
  let selection = 0;
  let request = 0;
  let disposed = false;

  function cancel(): void {
    request++;
    batch(() => {
      picking.value = sliding.value = undefined;
      problem.value = "";
    });
  }

  function detach(): void {
    selection++;
    stop?.();
    stop = undefined;
    batch(() => {
      cancel();
      snapshot.value = undefined;
      availableClips.value = [];
      subscriptionError.value = "";
    });
  }

  async function clear(): Promise<void> {
    if (disposed) return;
    cancel();
    await clearPosePreview(client);
  }

  async function target(target: EntityRef | undefined, scene?: string): Promise<void> {
    if (disposed) return;
    const previous = typeof entity === "number" ? entity : snapshot.value?.instance?.entity;
    const changedEntity = target !== entity;
    detach();
    entity = target;
    const mine = selection;
    if (changedEntity && previous !== undefined) {
      try {
        await client.call("animation.clear_preview_for", {
          entity: previous,
          ...(instance !== undefined && { instance }),
        });
      } catch (e) {
        if (mine === selection) ignoreMissingAnimation(e);
      }
    }
    if (mine !== selection || target === undefined) return;
    const listening = subscribe(target, ({ updates }) => {
      if (mine === selection && updates[0]) snapshot.value = updates[0];
    }).then(
      (end) => {
        if (mine === selection) stop = end;
        else end();
      },
      (e) => {
        if (mine !== selection) return;
        subscriptionError.value =
          e instanceof IcicleError && e.kind === "icicle.invalid_params" && e.path === "method"
            ? "Pose Preview is unavailable in this App."
            : (e as Error).message;
      },
    );
    if (scene !== undefined) {
      try {
        const { assets } = await client.call("asset.file", { path: sourceOf(scene) });
        if (mine === selection)
          availableClips.value = assets
            .filter((a) => a.kind === CLIP_KIND)
            .map((a) => `${a.kind}:${a.path}`);
      } catch (e) {
        if (mine === selection) throw e;
      }
    }
    await listening;
  }

  async function sample(ref: string, at: number, mine: number): Promise<void> {
    if (entity === undefined || mine !== request) return;
    sliding.value = at;
    try {
      await client.call("animation.preview", { entity, clip: ref, time: at });
    } catch (e) {
      if (mine === request) problem.value = (e as Error).message;
    } finally {
      if (mine === request) {
        batch(() => {
          picking.value = sliding.value = undefined;
        });
      }
    }
  }

  return {
    clips: computed(() => {
      const clips = availableClips.value;
      const ref = pose.value?.clip;
      return ref === undefined || clips.includes(ref) ? clips : [...clips, ref];
    }),
    clip,
    ready,
    supported: computed(() => !subscriptionError.value),
    time,
    duration: computed(() => (picking.value === undefined ? pose.value?.duration : undefined)),
    sliderTime: computed(() => sliding.value ?? time.value),
    status: computed(() => {
      const instance = snapshot.value?.instance;
      return (
        problem.value ||
        subscriptionError.value ||
        (instance?.state === "unavailable" ? (instance.reason ?? "The Scene is unavailable.") : "")
      );
    }),
    target,
    async pick(ref) {
      if (disposed || entity === undefined || subscriptionError.value) return;
      const mine = ++request;
      batch(() => {
        picking.value = ref;
        sliding.value = undefined;
        problem.value = "Loading the Clip…";
      });
      try {
        await client.call("asset.load", { ref });
        while (mine === request) {
          const info = await client.call("asset.info", { ref });
          if (mine !== request) return;
          if (info.state === "failed") throw new Error(`The Clip failed to load: ${info.error}`);
          if (info.state === "released") throw new Error("The Clip was released.");
          if (info.state === "ready") break;
          await after(16);
        }
        while (mine === request) {
          const state = snapshot.value;
          if (subscriptionError.value || (state && state.instance?.state !== "loading")) break;
          problem.value = "Waiting for the Scene…";
          await after(16);
        }
        if (mine !== request) return;
        problem.value = "";
        if (ready.value) await sample(ref, 0, mine);
      } catch (e) {
        if (mine === request) problem.value = (e as Error).message;
      } finally {
        if (mine === request) picking.value = undefined;
      }
    },
    async scrub(at) {
      const ref = pose.value?.clip;
      if (disposed || !ready.value || ref === undefined || picking.value !== undefined) return;
      problem.value = "";
      await sample(ref, at, ++request);
    },
    clear,
    cancelPending: cancel,
    dispose() {
      disposed = true;
      detach();
    },
  };
}
