import {
  type EntityRef,
  IcicleError,
  type InspectionClient,
  type InspectionMethods,
  type PosePreviewState,
} from "@icicle-engine/core/protocol-client";
import { state } from "./state.ts";

const CLIP_KIND = "icicle.animationClip";

type Subscribe = (
  entity: EntityRef,
  receive: (result: InspectionMethods["animation.preview_state"]["result"]) => void,
) => Promise<() => void>;

/** The Pose Preview of the selected Scene Instance in the Edit App. */
export interface PosePreview {
  readonly clips: () => readonly string[];
  readonly clip: () => string | undefined;
  readonly duration: () => number | undefined;
  readonly time: () => number | undefined;
  /** The native slider follows the latest input until the App replies. */
  readonly sliderTime: () => number | undefined;
  readonly ready: () => boolean;
  readonly supported: () => boolean;
  /** What the preview waits for, or what went wrong. */
  readonly status: () => PoseStatus | undefined;
  target(entity: EntityRef | undefined, scene?: string): Promise<void>;
  pick(clip: string): Promise<void>;
  scrub(time: number): Promise<void>;
  clear(): Promise<void>;
  /** Cancels pending Editor input when leaving Edit Mode. */
  cancelPending(): void;
  /** Retires this App's preview when the Session is replaced. */
  dispose(): void;
}

/** What the Pose Preview waits for, or what went wrong; `error` is the engine's own text. */
export type PoseStatus =
  | { kind: "loading" }
  | { kind: "waitingForScene" }
  | { kind: "unsupported" }
  | { kind: "sceneUnavailable" }
  | { kind: "clipReleased" }
  | { kind: "clipFailed"; error: string }
  | { kind: "failed"; error: string };

const failed = (e: unknown): PoseStatus => ({ kind: "failed", error: (e as Error).message });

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
  const availableClips = state<readonly string[]>([]);
  const snapshot = state<PosePreviewState | undefined>(undefined);
  const problem = state<PoseStatus | undefined>(undefined);
  const subscriptionError = state<PoseStatus | undefined>(undefined);
  const picking = state<string | undefined>(undefined);
  const sliding = state<number | undefined>(undefined);
  const pose = () => {
    const state = snapshot.get();
    if (state?.preview?.entity === state?.instance?.entity) return state?.preview ?? undefined;
  };
  const clip = () => picking.get() ?? pose()?.clip;
  const ready = () => snapshot.get()?.instance?.state === "ready";
  const time = () => (picking.get() === undefined ? pose()?.time : undefined);
  let entity: EntityRef | undefined;
  let stop: (() => void) | undefined;
  let selection = 0;
  let request = 0;
  let disposed = false;

  function cancel(): void {
    request++;
    picking.set(undefined);
    sliding.set(undefined);
    problem.set(undefined);
  }

  function detach(): void {
    selection++;
    stop?.();
    stop = undefined;
    cancel();
    snapshot.set(undefined);
    availableClips.set([]);
    subscriptionError.set(undefined);
  }

  async function clear(): Promise<void> {
    if (disposed) return;
    cancel();
    await clearPosePreview(client);
  }

  async function target(target: EntityRef | undefined, scene?: string): Promise<void> {
    if (disposed) return;
    const previous = typeof entity === "number" ? entity : snapshot.get()?.instance?.entity;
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
      if (mine === selection && updates[0]) snapshot.set(updates[0]);
    }).then(
      (end) => {
        if (mine === selection) stop = end;
        else end();
      },
      (e) => {
        if (mine !== selection) return;
        subscriptionError.set(
          e instanceof IcicleError && e.kind === "icicle.invalid_params" && e.path === "method"
            ? { kind: "unsupported" }
            : failed(e),
        );
      },
    );
    if (scene !== undefined) {
      try {
        const { assets } = await client.call("asset.file", { path: sourceOf(scene) });
        if (mine === selection)
          availableClips.set(
            assets.filter((a) => a.kind === CLIP_KIND).map((a) => `${a.kind}:${a.path}`),
          );
      } catch (e) {
        if (mine === selection) throw e;
      }
    }
    await listening;
  }

  async function sample(ref: string, at: number, mine: number): Promise<void> {
    if (entity === undefined || mine !== request) return;
    sliding.set(at);
    try {
      await client.call("animation.preview", { entity, clip: ref, time: at });
    } catch (e) {
      if (mine === request) problem.set(failed(e));
    } finally {
      if (mine === request) {
        picking.set(undefined);
        sliding.set(undefined);
      }
    }
  }

  return {
    clips: () => {
      const clips = availableClips.get();
      const ref = pose()?.clip;
      return ref === undefined || clips.includes(ref) ? clips : [...clips, ref];
    },
    clip,
    ready,
    supported: () => !subscriptionError.get(),
    time,
    duration: () => (picking.get() === undefined ? pose()?.duration : undefined),
    sliderTime: () => sliding.get() ?? time(),
    status: () => {
      const instance = snapshot.get()?.instance;
      const problems = problem.get() ?? subscriptionError.get();
      if (problems || instance?.state !== "unavailable") return problems;
      return instance.reason
        ? { kind: "failed", error: instance.reason }
        : { kind: "sceneUnavailable" };
    },
    target,
    async pick(ref) {
      if (disposed || entity === undefined || subscriptionError.get()) return;
      const mine = ++request;
      picking.set(ref);
      sliding.set(undefined);
      problem.set({ kind: "loading" });
      try {
        await client.call("asset.load", { ref });
        while (mine === request) {
          const info = await client.call("asset.info", { ref });
          if (mine !== request) return;
          if (info.state === "failed") {
            problem.set({ kind: "clipFailed", error: String(info.error) });
            return;
          }
          if (info.state === "released") {
            problem.set({ kind: "clipReleased" });
            return;
          }
          if (info.state === "ready") break;
          await after(16);
        }
        while (mine === request) {
          const state = snapshot.get();
          if (subscriptionError.get() || (state && state.instance?.state !== "loading")) break;
          problem.set({ kind: "waitingForScene" });
          await after(16);
        }
        if (mine !== request) return;
        problem.set(undefined);
        if (ready()) await sample(ref, 0, mine);
      } catch (e) {
        if (mine === request) problem.set(failed(e));
      } finally {
        if (mine === request) picking.set(undefined);
      }
    },
    async scrub(at) {
      const ref = pose()?.clip;
      if (disposed || !ready() || ref === undefined || picking.get() !== undefined) return;
      problem.set(undefined);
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
